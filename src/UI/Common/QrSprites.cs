using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace PeakCSR
{
    // 手册内二维码 Sprite 加载与缓存
    // 图片以 EmbeddedResource 打进 dll, LogicalName 见 PeakCSR.csproj
    // 与 FlagSprites 同路子: TMP 字体没有 emoji/二维码字形, 必须走位图 Image
    public static class QrSprites
    {
        // 赞助收款码 (微信支付)
        public const string SponsorWechatPay = "PeakCSR.qr.wechat-pay";
        // 社区交流群 (QQ 群)
        public const string CommunityQqGroup = "PeakCSR.qr.qq-group";

        // resName -> Sprite; null 表示已尝试加载但资源不存在, 避免反复反射查找
        private static readonly Dictionary<string, Sprite> _cache =
            new Dictionary<string, Sprite>(StringComparer.Ordinal);

        private static readonly Assembly _asm = typeof(QrSprites).Assembly;

        // 取二维码 Sprite; 资源缺失时返回 null, 调用方据此隐藏整块
        public static Sprite Get(string resName)
        {
            if (string.IsNullOrEmpty(resName)) return null;

            Sprite cached;
            if (_cache.TryGetValue(resName, out cached)) return cached;

            Sprite loaded = Load(resName);
            _cache[resName] = loaded;
            return loaded;
        }

        private static Sprite Load(string resName)
        {
            try
            {
                using (Stream stream = _asm.GetManifestResourceStream(resName))
                {
                    if (stream == null) return null;
                    byte[] bytes = new byte[stream.Length];
                    int read = 0;
                    while (read < bytes.Length)
                    {
                        int n = stream.Read(bytes, read, bytes.Length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read <= 0) return null;

                    // 2x2 只是占位, LoadImage 会按文件头重设尺寸
                    // 二维码要放大显示, 开启 mipmap 让小尺寸预览不发糊
                    Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, true);
                    tex.filterMode = FilterMode.Bilinear;
                    tex.wrapMode = TextureWrapMode.Clamp;
                    if (!ImageConversion.LoadImage(tex, bytes, false))
                    {
                        UnityEngine.Object.Destroy(tex);
                        return null;
                    }
                    tex.name = "PeakCSR_Qr_" + resName;

                    Sprite sprite = Sprite.Create(
                        tex,
                        new Rect(0f, 0f, tex.width, tex.height),
                        new Vector2(0.5f, 0.5f),
                        100f, 0u, SpriteMeshType.FullRect);
                    sprite.name = tex.name;
                    return sprite;
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 二维码资源加载失败 (" + resName + "): " + ex.Message);
                return null;
            }
        }

        // 窗口重建时 Sprite 可复用, 但 Texture2D 必须释放, 否则泄漏
        public static void Clear()
        {
            foreach (KeyValuePair<string, Sprite> kv in _cache)
            {
                Sprite s = kv.Value;
                if (s == null) continue;
                Texture2D tex = s.texture;
                UnityEngine.Object.Destroy(s);
                if (tex != null) UnityEngine.Object.Destroy(tex);
            }
            _cache.Clear();
        }
    }
}

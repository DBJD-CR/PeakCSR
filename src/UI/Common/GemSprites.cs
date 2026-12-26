using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace PeakCSR
{
    // 宝石图标 Sprite 加载与缓存
    //
    // 图片取自 PEAK 原版四种护符/宝石道具图标, 构建时以 EmbeddedResource 打进 dll,
    // 资源名为 PeakCSR.assets.gems.<color>.png
    //
    // 与 FlagSprites / QrSprites 同路子: TMP 字体没有图标字形, 必须走位图 Image
    public static class GemSprites
    {
        // 与 SeedTypePredictor 的宝石枚举一致: 0 黄 / 1 蓝 / 2 红 / 3 绿
        private static readonly string[] Names = { "yellow", "blue", "red", "green" };

        private const string ResourcePrefix = "PeakCSR.assets.gems.";
        private const string ResourceSuffix = ".png";

        private static readonly Dictionary<int, Sprite> _cache = new Dictionary<int, Sprite>();
        private static readonly Assembly _asm = typeof(GemSprites).Assembly;

        // 取宝石图标 Sprite; 未知类型或资源缺失返回 null, 调用方据此隐藏 Image
        public static Sprite Get(int kind)
        {
            if (kind < 0 || kind >= Names.Length) return null;

            Sprite cached;
            if (_cache.TryGetValue(kind, out cached)) return cached;

            Sprite loaded = Load(Names[kind]);
            _cache[kind] = loaded;
            return loaded;
        }

        private static Sprite Load(string name)
        {
            try
            {
                string resName = ResourcePrefix + name + ResourceSuffix;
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

                    // 2x2 只是占位, LoadImage 会按 PNG 头重设尺寸
                    Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
                    tex.filterMode = FilterMode.Bilinear;
                    tex.wrapMode = TextureWrapMode.Clamp;
                    if (!ImageConversion.LoadImage(tex, bytes, false))
                    {
                        UnityEngine.Object.Destroy(tex);
                        return null;
                    }
                    tex.name = "PeakCSR_Gem_" + name;

                    Sprite sprite = Sprite.Create(
                        tex,
                        new Rect(0f, 0f, tex.width, tex.height),
                        new Vector2(0.5f, 0.5f),
                        100f, 0u, SpriteMeshType.FullRect);
                    sprite.name = "PeakCSR_Gem_" + name;
                    return sprite;
                }
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 宝石图标资源加载失败 (" + name + "): " + ex.Message);
                return null;
            }
        }

        // 插件卸载时释放静态缓存, 避免 Texture2D 泄漏
        public static void Clear()
        {
            foreach (KeyValuePair<int, Sprite> kv in _cache)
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

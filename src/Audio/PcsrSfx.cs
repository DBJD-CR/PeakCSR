using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using BepInEx.Configuration;
using UnityEngine;
using UnityEngine.Audio;
using UnityEngine.Networking;

namespace PeakCSR
{
    // 音效门面: 负责定位音频目录、异步预热、AudioSource 池、统一播放入口
    public sealed class PcsrSfx : MonoBehaviour
    {
        private const int SourceCount = 6;
        // 池内 AudioSource 的名字, 便于在 Profiler / 场景树里认出来
        private const string HostName = "PeakCSR_Sfx";

        public static PcsrSfx Instance { get; private set; }

        private static ConfigEntry<bool> _enabled;
        private static ConfigEntry<float> _volume;

        // 基名 -> 已就绪的 AudioClip; 未加载成功的键不会存在
        private readonly Dictionary<string, AudioClip> _clips =
            new Dictionary<string, AudioClip>(StringComparer.Ordinal);

        private AudioSource[] _sources;
        private int _nextSource;
        private bool _ready;
        private bool _loadStarted;
        private AudioMixerGroup _mixerGroup;

        // 诊断: 一次预热结束后汇总输出, 避免每条音效刷一行
        private int _loadedCount;
        private int _missingCount;

        // ===== 生命周期 =====

        public static void Initialize(ConfigEntry<bool> enabled, ConfigEntry<float> volume)
        {
            _enabled = enabled;
            _volume = volume;
            if (Instance != null) return;

            GameObject go = new GameObject(HostName);
            DontDestroyOnLoad(go);
            go.AddComponent<PcsrSfx>();
        }

        private void Awake()
        {
            Instance = this;
            BuildSources();
            TryBorrowMixerGroup();
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(Instance, this)) Instance = null;
            // AudioClip 是运行时创建的, 必须显式释放, 否则换场景后仍然驻留
            foreach (KeyValuePair<string, AudioClip> kv in _clips)
            {
                if (kv.Value != null) Destroy(kv.Value);
            }
            _clips.Clear();
        }

        private void Start()
        {
            if (_loadStarted) return;
            _loadStarted = true;
            StartCoroutine(LoadAllRoutine());
        }

        // ===== AudioSource 池 =====

        private void BuildSources()
        {
            _sources = new AudioSource[SourceCount];
            for (int i = 0; i < SourceCount; i++)
            {
                AudioSource src = gameObject.AddComponent<AudioSource>();
                // UI 音效必须是 2D: spatialBlend = 0 时 Unity 完全跳过 3D 衰减计算
                src.playOnAwake = false;
                src.loop = false;
                src.spatialBlend = 0f;
                src.dopplerLevel = 0f;
                src.volume = 1f;
                src.pitch = 1f;
                _sources[i] = src;
            }
        }

        // 借用游戏自身的 SFX 混音组, 让玩家的"音效音量"滑条与静音开关同样生效。
        // SFX_Player.instance 只在场景内组件 Start 之后才有值, 所以这里失败是常态,
        // 拿不到就走 Master, 后续 Play 时会再尝试一次。
        private void TryBorrowMixerGroup()
        {
            if (_mixerGroup != null) return;
            try
            {
                if (SFX_Player.instance != null)
                {
                    _mixerGroup = SFX_Player.instance.defaultMixerGroup;
                }
            }
            catch
            {
                // 游戏版本差异导致字段缺失时静默降级
            }
        }

        // ===== 加载 =====

        private IEnumerator LoadAllRoutine()
        {
            TryBorrowMixerGroup();

            string dir = ResolveAudioDir();
            if (string.IsNullOrEmpty(dir))
            {
                PcsrLog.LogWarning("[PeakCSR] 无法定位音效目录, 全部音效将静默跳过。");
                _ready = true;
                yield break;
            }
            if (!Directory.Exists(dir))
            {
                PcsrLog.LogWarning("[PeakCSR] 音效目录不存在: " + dir + " (全部音效静默跳过)");
                _ready = true;
                yield break;
            }

            List<string> names = PcsrSfxCatalog.DistinctFileNames();
            for (int i = 0; i < names.Count; i++)
            {
                string baseName = names[i];
                string path = ResolveFilePath(dir, baseName);
                if (path == null)
                {
                    _missingCount++;
                    continue;
                }

                AudioType type;
                if (!TryResolveAudioType(path, out type))
                {
                    _missingCount++;
                    PcsrLog.LogWarning("[PeakCSR] 音效扩展名不支持: " + path);
                    continue;
                }

                yield return LoadOne(baseName, path, type);
            }

            _ready = true;
            PcsrLog.LogInfo("[PeakCSR] 音效预热完成: " + _loadedCount + " 个已加载"
                + (_missingCount > 0 ? ", " + _missingCount + " 个缺失 (对应功能静默)" : "")
                + "，目录: " + dir);
        }

        private IEnumerator LoadOne(string baseName, string path, AudioType type)
        {
            string uri = new Uri(path).AbsoluteUri;
            UnityWebRequest request = null;
            try
            {
                request = UnityWebRequestMultimedia.GetAudioClip(uri, type);
            }
            catch (Exception ex)
            {
                PcsrLog.LogWarning("[PeakCSR] 创建音效请求失败 (" + baseName + "): " + ex.Message);
            }

            if (request != null)
            {
                yield return request.SendWebRequest();

                AudioClip clip = null;
                try
                {
                    if (request.result == UnityWebRequest.Result.Success)
                    {
                        clip = DownloadHandlerAudioClip.GetContent(request);
                    }
                    else
                    {
                        PcsrLog.LogWarning("[PeakCSR] 音效加载失败 (" + baseName + "): " + request.error);
                    }
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] 音效解码失败 (" + baseName + "): " + ex.Message);
                }

                request.Dispose();

                if (clip != null)
                {
                    // 命名成基名, 便于 Profiler 里认出是谁占的内存
                    clip.name = "PcsrSfx_" + baseName;
                    _clips[baseName] = clip;
                    _loadedCount++;
                    yield break;
                }
            }

            _missingCount++;
        }

        // 按 .ogg -> .mp3 -> .wav 顺序探测实际存在的文件
        private static string ResolveFilePath(string dir, string baseName)
        {
            string[] exts = PcsrSfxCatalog.Extensions;
            for (int i = 0; i < exts.Length; i++)
            {
                string candidate = Path.Combine(dir, baseName + exts[i]);
                try
                {
                    if (File.Exists(candidate)) return candidate;
                }
                catch
                {
                }
            }
            return null;
        }

        private static bool TryResolveAudioType(string path, out AudioType type)
        {
            string ext = Path.GetExtension(path) ?? "";
            if (ext.Equals(".ogg", StringComparison.OrdinalIgnoreCase))
            {
                type = AudioType.OGGVORBIS;
                return true;
            }
            if (ext.Equals(".mp3", StringComparison.OrdinalIgnoreCase))
            {
                type = AudioType.MPEG;
                return true;
            }
            if (ext.Equals(".wav", StringComparison.OrdinalIgnoreCase))
            {
                type = AudioType.WAV;
                return true;
            }
            type = AudioType.UNKNOWN;
            return false;
        }

        // 音效目录 = 插件 dll 所在目录下的 audio/
        // 插件 dll 的目录就是 BepInEx/plugins/<包名>/, 不依赖包名硬编码,
        // 将来改 Thunderstore 作者名也不会失效
        private static string ResolveAudioDir()
        {
            try
            {
                string asmPath = typeof(PcsrSfx).Assembly.Location;
                if (!string.IsNullOrEmpty(asmPath))
                {
                    string asmDir = Path.GetDirectoryName(asmPath);
                    if (!string.IsNullOrEmpty(asmDir)) return Path.Combine(asmDir, "audio");
                }
            }
            catch
            {
            }

            try
            {
                return Path.Combine(BepInEx.Paths.PluginPath, "DBJD-CR-PeakCSR", "audio");
            }
            catch
            {
                return "";
            }
        }

        // ===== 播放 =====

        // 播放入口。pitch / volumeScale 用于倒计时升调等场景, 默认 1.0
        // 返回 false 表示没有发出任何声音 (总开关关闭 / 未就绪 / 该音效缺失)
        public static bool Play(PcsrSfxId id, float pitch = 1f, float volumeScale = 1f)
        {
            PcsrSfx inst = Instance;
            if (inst == null) return false;
            return inst.PlayInternal(id, pitch, volumeScale);
        }

        private bool PlayInternal(PcsrSfxId id, float pitch, float volumeScale)
        {
            if (_enabled != null && !_enabled.Value) return false;
            if (!_ready) return false;

            string baseName = PcsrSfxCatalog.FileNameOf(id);
            if (string.IsNullOrEmpty(baseName)) return false;

            AudioClip clip;
            if (!_clips.TryGetValue(baseName, out clip) || clip == null) return false;

            if (_sources == null || _sources.Length == 0) return false;

            // 混音组可能在场景切换后才可用, 每次播放顺带补一次
            if (_mixerGroup == null) TryBorrowMixerGroup();

            float vol = _volume != null ? Mathf.Clamp01(_volume.Value) : 1f;
            vol *= Mathf.Max(0f, volumeScale);
            if (vol <= 0f) return false;

            // round-robin 复用: 短音效之间不会互相等待, 连点也能立刻响应
            AudioSource src = _sources[_nextSource];
            _nextSource = (_nextSource + 1) % _sources.Length;

            src.pitch = pitch > 0.01f ? pitch : 1f;
            src.volume = vol;
            src.outputAudioMixerGroup = _mixerGroup;
            src.clip = clip;
            src.Play();
            return true;
        }
    }
}

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using RankedPeak.Ui;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace PeakCSR
{
    // 主菜单闲时分帧预热: 把首次打开 UI 时的建控件、字体光栅化、圆角贴图生成和 Shader 变体编译提前摊到闲时帧里
    // 所有预热均不发网络请求、不播音效、不写 _open / ModalGuard 状态, 临时激活时强制 CanvasGroup alpha=0 且禁射线
    public sealed class UiPrewarmService : MonoBehaviour
    {
        private const float StartDelaySeconds = 4f;
        private const float YieldBetweenChunksSeconds = 0.08f;

        private static UiPrewarmService _instance;

        public static void StartIfNeeded()
        {
            if (_instance != null) return;
            GameObject go = new GameObject("PeakCSR_UiPrewarm");
            DontDestroyOnLoad(go);
            _instance = go.AddComponent<UiPrewarmService>();
        }

        private void Start()
        {
            StartCoroutine(PrewarmRoutine());
        }

        internal static CanvasGroup BeginHiddenActivation(GameObject root, out bool addedCg)
        {
            CanvasGroup cg = root.GetComponent<CanvasGroup>();
            addedCg = cg == null;
            if (addedCg) cg = root.AddComponent<CanvasGroup>();
            cg.alpha = 0f;
            cg.interactable = false;
            cg.blocksRaycasts = false;
            return cg;
        }

        internal static void EndHiddenActivation(GameObject root, CanvasGroup cg, bool addedCg)
        {
            RestoreCanvasGroup(cg, addedCg);
            if (root != null && root.activeSelf) root.SetActive(false);
        }

        private static void RestoreCanvasGroup(CanvasGroup cg, bool addedCg)
        {
            if (cg != null)
            {
                cg.alpha = 1f;
                cg.interactable = true;
                cg.blocksRaycasts = true;
                if (addedCg) UnityEngine.Object.Destroy(cg);
            }
        }

        // 对当前激活的 UI 子树执行一次网格生成, 触发字形光栅化/图集扩容/材质变体编译
        internal static void FlushLabelsUnder(Component root)
        {
            if (root == null) return;
            TMP_Text[] labels = root.GetComponentsInChildren<TMP_Text>(false);
            for (int i = 0; i < labels.Length; i++)
            {
                TMP_Text lbl = labels[i];
                if (lbl == null || string.IsNullOrEmpty(lbl.text)) continue;
                try { lbl.ForceMeshUpdate(true, false); } catch { }
            }
        }

        private static bool IsIdleForPrewarm()
        {
            if (ModalGuard.AnyOpen || PeakCsrPrompt.IsOpen || HandbookView.IsAnyOpen || InboxView.IsAnyOpen)
                return false;
            if (PcsrMenuWindow.Instance != null && PcsrMenuWindow.Instance.IsOpen) return false;
            if (LiveChatOverlay.TypingActive) return false;
            string scene = SceneManager.GetActiveScene().name;
            return LiveChatChannelController.IsMainMenuSceneName(scene);
        }

        private IEnumerator PrewarmRoutine()
        {
            yield return new WaitForSecondsRealtime(StartDelaySeconds);
            Stopwatch sw = Stopwatch.StartNew();

            yield return PrewarmSafeRoutine(sw);
        }

        private IEnumerator PrewarmSafeRoutine(Stopwatch sw)
        {
            yield return RunInnerPrewarm(sw);
        }

        // 将可能抛错的单步包进独立迭代器外层逐个调度, 避免迭代器体内 try-catch + yield 限制
        private IEnumerator RunInnerPrewarm(Stopwatch sw)
        {
            UiKit.EnsureEventSystem();
            Canvas canvas = NativeUiFactory.GetCanvas();
            if (canvas == null) yield break;

            yield return StepSafe(WarmRoundedSprites);
            yield return new WaitForSecondsRealtime(YieldBetweenChunksSeconds);

            PcsrMenuWindow menu = PcsrMenuWindow.Instance;
            if (menu != null)
            {
                yield return RunStep(menu.PrewarmUi);
                yield return WarmOneRoot(menu.panel);
            }

            yield return RunLazyOverlay<PostMatchReportView>("PeakCSR_PostMatchReport", (v) => v.PrewarmUi());
            yield return RunLazyOverlay<PbBoardView>("PeakCSR_PbBoard", (v) => v.PrewarmUi());
            yield return RunLazyOverlay<LadderBoardView>("PeakCSR_LadderBoard", (v) => v.PrewarmUi());
            yield return RunLazyOverlay<GlobalMatchesView>("PeakCSR_GlobalMatches", (v) => v.PrewarmUi());
            yield return RunLazyOverlay<InboxView>("PeakCSR_Inbox", (v) => v.PrewarmUi());
            yield return RunLazyOverlay<HistoryReportView>("PeakCSR_HistoryReport", (v) => v.PrewarmUi());
            yield return RunLazyOverlay<ReplayLibraryView>("PeakCSR_ReplayLibraryWindow", (v) => v.PrewarmUi());

            // 档案页按页分帧预热, 再补下拉行与隐藏渲染预热
            ProfileCardView profile = ProfileCardView.Instance;
            if (profile == null) profile = UnityEngine.Object.FindAnyObjectByType<ProfileCardView>();
            if (profile != null)
            {
                ProfileCardView p = profile;
                yield return RunStep(p.PrewarmShell);
                for (int i = 0; i < 3; i++)
                {
                    int idx = i;
                    yield return RunStep(() => p.PrewarmPage(idx));
                }
                yield return RunStep(p.PrewarmDropdownRows);
                while (!IsIdleForPrewarm()) yield return new WaitForSecondsRealtime(1f);
                yield return SafeNested(p.PrewarmRenderPages());
            }

            // 手册四个 Tab 分页预热与预渲染
            HandbookView hb = UnityEngine.Object.FindAnyObjectByType<HandbookView>();
            if (hb != null)
            {
                yield return RunStep(hb.PrewarmShell);
                for (int i = 0; i < 4; i++)
                {
                    int idx = i;
                    yield return RunStep(() => hb.PrewarmPage(idx));
                }
                while (!IsIdleForPrewarm()) yield return new WaitForSecondsRealtime(1f);
                yield return SafeNested(hb.PrewarmRenderPages());
            }

            // 通用字形批量预热: 词典里的常用汉字/标点提前灌进 DetailFont / DisplayFont 图集
            while (!IsIdleForPrewarm()) yield return new WaitForSecondsRealtime(1f);
            yield return SafeNested(WarmCommonGlyphs(canvas.transform));

            PcsrLog.LogInfo("[PeakCSR] UI 闲时预热完成, 累计耗时约 " + sw.Elapsed.TotalSeconds.ToString("F2") + "s。");
        }

        // 包装非 yield 步骤, 异常不会中断后续窗口的预热
        private static void SafeCall(Action action)
        {
            try { action(); }
            catch (Exception ex) { PcsrLog.LogWarning("[PeakCSR] UI 预热单步跳过: " + ex.Message); }
        }

        private static IEnumerator StepSafe(Action action)
        {
            SafeCall(action);
            yield return null;
        }

        private static IEnumerator SafeNested(IEnumerator inner)
        {
            while (true)
            {
                bool moved;
                try
                {
                    moved = inner.MoveNext();
                }
                catch (Exception ex)
                {
                    PcsrLog.LogWarning("[PeakCSR] UI 预热子步骤跳过: " + ex.Message);
                    yield break;
                }
                if (!moved) yield break;
                yield return inner.Current;
            }
        }

        private static void WarmRoundedSprites()
        {
            // 借用公开工厂接口触发圆角贴图 SpriteCache, 用完即销毁临时节点
            GameObject holder = new GameObject("PcsrSpriteWarmup", typeof(RectTransform));
            holder.transform.SetParent(NativeUiFactory.GetCanvas().transform, false);
            holder.SetActive(false);
            Transform p = holder.transform;
            PeakWindowStyle.CreateWindow(p, "WarmWin", 100f, 100f, 30f, "预热", "warm");
            PeakWindowStyle.CreateBox(p, "WarmBox", "标题", 0f, 0f, 100f, 50f);
            PeakWindowStyle.CreatePill(p, "WarmPill", "按钮", 0f, 0f, 80f, 36f, 16f);
            PeakWindowStyle.CreateSurface(p, "WarmSurf", Color.white, 2);
            PeakWindowStyle.CreateSurface(p, "WarmSurf6", Color.white, 6);
            PeakWindowStyle.CreateSurface(p, "WarmSurf8", Color.white, 8);
            PeakWindowStyle.CreateSurface(p, "WarmSurf10", Color.white, 10);
            PeakWindowStyle.CreateSurface(p, "WarmSurf11", Color.white, 11);
            PeakWindowStyle.CreateSurface(p, "WarmSurf20", Color.white, 20);
            PeakWindowStyle.CreateSeparator(p, "WarmSep", 0f, 0f, 100f);
            PeakWindowStyle.CreateSlider(p, "WarmSlider", 0f, 0f, 100f, 24f);
            PeakWindowStyle.CreateInputField(p, "WarmInput", "", 0f, 0f, 100f, 40f, 16f);
            UnityEngine.Object.Destroy(holder);
        }

        private IEnumerator RunStep(Action step)
        {
            while (!IsIdleForPrewarm()) yield return new WaitForSecondsRealtime(0.5f);
            SafeCall(step);
            yield return new WaitForSecondsRealtime(YieldBetweenChunksSeconds);
        }

        private static IEnumerator RunLazyOverlay<T>(string hostName, Action<T> prewarm) where T : Component
        {
            T inst = UnityEngine.Object.FindAnyObjectByType<T>();
            if (inst == null)
            {
                GameObject host = new GameObject(hostName);
                DontDestroyOnLoad(host);
                inst = host.AddComponent<T>();
            }
            T target = inst;
            yield return RunStepStatic(() => prewarm(target));
        }

        private static IEnumerator RunStepStatic(Action step)
        {
            while (!IsIdleForPrewarm()) yield return new WaitForSecondsRealtime(0.5f);
            SafeCall(step);
            yield return new WaitForSecondsRealtime(YieldBetweenChunksSeconds);
        }

        private IEnumerator WarmOneRoot(GameObject root)
        {
            if (root == null) yield break;
            while (!IsIdleForPrewarm()) yield return new WaitForSecondsRealtime(0.5f);

            CanvasGroup cg = BeginHiddenActivation(root, out bool addedCg);
            bool prevActive = root.activeSelf;
            if (!prevActive) root.SetActive(true);
            FlushLabelsUnder(root.transform);
            if (prevActive) RestoreCanvasGroup(cg, addedCg);
            else EndHiddenActivation(root, cg, addedCg);
            yield return new WaitForSecondsRealtime(YieldBetweenChunksSeconds);
        }

        private IEnumerator WarmCommonGlyphs(Transform canvasTransform)
        {
            HashSet<char> chars = new HashSet<char>();
            const BindingFlags bf = BindingFlags.Static | BindingFlags.NonPublic;
            foreach (string fieldName in new[] { "ZhStrings", "EnStrings" })
            {
                FieldInfo f = typeof(CsrLoc).GetField(fieldName, bf);
                Dictionary<string, string> dict = f != null ? f.GetValue(null) as Dictionary<string, string> : null;
                if (dict == null) continue;
                foreach (KeyValuePair<string, string> kv in dict)
                {
                    CollectChars(kv.Key, chars);
                    CollectChars(kv.Value, chars);
                }
            }
            CollectChars("0123456789+-*/%.#|:/()[]【】《》·•—…°↑↓→←✓✕!?,;:'\" ", chars);

            List<char> list = new List<char>(chars);
            list.Sort();

            GameObject probeGo = new GameObject("PcsrGlyphWarmProbe", typeof(RectTransform), typeof(TextMeshProUGUI));
            probeGo.transform.SetParent(canvasTransform, false);
            RectTransform prt = (RectTransform)probeGo.transform;
            prt.sizeDelta = new Vector2(1600f, 600f);
            CanvasGroup cg = BeginHiddenActivation(probeGo, out bool addedCg);
            probeGo.SetActive(true);

            TextMeshProUGUI label = probeGo.GetComponent<TextMeshProUGUI>();
            TMP_FontAsset detailFont = NativeUiFactory.GetDetailFont();
            TMP_FontAsset displayFont = NativeUiFactory.GetFont();

            const int ChunkSize = 220;
            string[] builderBuf = new string[ChunkSize];
            try
            {
                for (int pass = 0; pass < 3; pass++)
                {
                    TMP_FontAsset font = pass == 2 ? displayFont : detailFont;
                    if (font == null) continue;
                    label.font = font;
                    label.fontSize = pass == 0 ? 18f : (pass == 1 ? 26f : 40f);
                    for (int styleIdx = 0; styleIdx < (pass == 2 ? 2 : 1); styleIdx++)
                    {
                        label.fontStyle = styleIdx == 0 ? FontStyles.Normal : FontStyles.Bold;
                        for (int start = 0; start < list.Count; start += ChunkSize)
                        {
                            int count = Mathf.Min(ChunkSize, list.Count - start);
                            for (int i = 0; i < count; i++) builderBuf[i] = list[start + i].ToString();
                            label.text = string.Join(" ", builderBuf, 0, count);
                            try { label.ForceMeshUpdate(true, false); } catch { }
                        }
                    }
                }
            }
            finally
            {
                probeGo.SetActive(false);
                EndHiddenActivation(probeGo, cg, addedCg);
                UnityEngine.Object.Destroy(probeGo);
            }
            yield return null;
        }

        private static void CollectChars(string text, HashSet<char> into)
        {
            if (string.IsNullOrEmpty(text)) return;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (char.IsLetterOrDigit(c) || c > 127) into.Add(c);
            }
        }
    }
}

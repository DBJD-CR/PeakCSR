using RankedPeak.Services;
using RankedPeak.Ui.Native;
using UnityEngine;
using UnityEngine.UI;

namespace PeakCSR
{
    // 开赛倒计时前阶段, 在屏幕中央说明文字下方横排展示
    // 本局 4 个群系对应的宝石道具图标, 顺序为群系 1 → 4
    //
    // 判据与 RANKED RaceCountdownOverlay 同源: RaceService.MsUntilStart > 3000 即还未进入 3 秒倒数
    public sealed class GemCountdownOverlay : MonoBehaviour
    {
        // 3 / 2 / 1 倒数起点 (毫秒): 一旦进入就立即隐藏图标
        private const float CountdownStartMs = 3000f;
        private const float IconSize = 64f;
        private const float IconGap = 22f;
        // 相对屏幕中心的垂直偏移: 位于倒计时说明文字下方
        // RANKED 倒计时 root 中心 y=60、高 320, 说明文字底约 -226, 再下移 54 放 64 高图标行
        private const float RowCenterY = -280f;
        private const float FadeInSeconds = 0.16f;

        private RectTransform _row;
        private CanvasGroup _group;
        private Image[] _icons;
        private bool _visible;
        private float _shownAt;
        private int _shownSeed = int.MinValue;

        private void Update()
        {
            bool show = false;
            int seedType = -1;
            try
            {
                RaceService svc = RaceService.Instance;
                if (svc != null && PcsrLiveRaceGate.IsRacerView())
                {
                    long? ms = svc.MsUntilStart;
                    if (ms.HasValue && ms.Value > CountdownStartMs)
                    {
                        seedType = ResolveSeedType();
                        show = seedType >= 0;
                    }
                }
            }
            catch
            {
                show = false;
            }

            if (!show)
            {
                if (_visible) HideRow();
                _shownSeed = int.MinValue;
                return;
            }

            if (!_visible || seedType != _shownSeed) ShowRow(seedType);
            FadeTick();
        }

        private static int ResolveSeedType()
        {
            int seedType = SeedTypeDriver.LastSeedType;
            if (seedType >= 0) return seedType;
            MatchCoordinator mc = MatchCoordinator.Instance;
            MatchSession session = mc != null ? mc.CurrentSession : null;
            if (session != null && session.SeedType >= 0) return session.SeedType;
            return -1;
        }

        private void ShowRow(int seedType)
        {
            NativeUiFactory.EnsureCanvasAlive();
            if (!EnsureBuilt())
            {
                _visible = false;
                return;
            }

            ApplyIcons(seedType);
            _shownSeed = seedType;
            _visible = true;
            _shownAt = Time.unscaledTime;
            if (_group != null) _group.alpha = 0f;
            if (_row != null && !_row.gameObject.activeSelf) _row.gameObject.SetActive(true);
        }

        private void FadeTick()
        {
            if (_group == null) return;
            float t = Mathf.Clamp01((Time.unscaledTime - _shownAt) / FadeInSeconds);
            _group.alpha = t;
        }

        private void HideRow()
        {
            _visible = false;
            if (_row != null) _row.gameObject.SetActive(false);
        }

        private bool EnsureBuilt()
        {
            // 画布可能被场景切换销毁: 节点随父级一起失效时重建
            if (_row != null && _row.parent != null) return true;

            _row = null;
            _group = null;
            _icons = null;

            Canvas canvas = null;
            try { canvas = NativeUiFactory.GetCanvas(); }
            catch { canvas = null; }
            if (canvas == null) return false;

            GameObject rowGo = new GameObject("PeakCSR_GemCountdownRow", typeof(RectTransform));
            rowGo.transform.SetParent(canvas.transform, false);
            _row = (RectTransform)rowGo.transform;
            _row.anchorMin = new Vector2(0.5f, 0.5f);
            _row.anchorMax = new Vector2(0.5f, 0.5f);
            _row.pivot = new Vector2(0.5f, 0.5f);
            _row.sizeDelta = new Vector2(
                SeedTypePredictor.Count * IconSize + (SeedTypePredictor.Count - 1) * IconGap, IconSize);
            _row.anchoredPosition = new Vector2(0f, RowCenterY);

            _group = rowGo.AddComponent<CanvasGroup>();
            _group.alpha = 0f;
            _group.blocksRaycasts = false;
            _group.interactable = false;

            _icons = new Image[SeedTypePredictor.Count];
            for (int i = 0; i < _icons.Length; i++)
            {
                GameObject iconGo = new GameObject("Gem" + (i + 1), typeof(RectTransform), typeof(Image));
                iconGo.transform.SetParent(rowGo.transform, false);
                RectTransform rt = (RectTransform)iconGo.transform;
                NativeUiFactory.Place(rt, i * (IconSize + IconGap), 0f, IconSize, IconSize);
                Image img = iconGo.GetComponent<Image>();
                img.raycastTarget = false;
                img.preserveAspect = true;
                img.enabled = false;
                _icons[i] = img;
            }
            rowGo.SetActive(false);
            return true;
        }

        private void ApplyIcons(int seedType)
        {
            if (_icons == null) return;
            for (int i = 0; i < _icons.Length; i++)
            {
                // 群系 i (1 起) 的宝石类型 = (seedType + i) % 4, 与 SeedTypePredictor 同口径
                int kind = (seedType + i) % SeedTypePredictor.Count;
                Sprite sprite = GemSprites.Get(kind);
                Image img = _icons[i];
                if (img == null) continue;
                img.sprite = sprite;
                img.enabled = sprite != null;
            }
        }
    }
}

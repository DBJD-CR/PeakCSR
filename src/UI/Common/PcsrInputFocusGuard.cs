using RankedPeak.Ui;
using RankedPeak.Ui.Native;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;

namespace PeakCSR
{
    // 输入框辅助守卫: 字符输入完全交给 TMP_InputField 原生管线 (与 RANKED 原生输入框一致),
    // 这里只处理 IME 模式、点击焦点认领、ModalGuard.TextInputActive 同步和 Esc 防连带关窗
    public sealed class PcsrInputFocusGuard : MonoBehaviour
    {
        private TMP_InputField _input;
        private bool _alphanumericOnly;
        private bool _modalTextFlagSet;
        private bool _wasFocused;

        // 最近一次输入框消费 Esc 的帧号, 供宿主窗口 Update 跳过当次 Esc 关窗
        public static int LastInputEscapeFrame { get; private set; } = -100;

        public void Init(TMP_InputField input, bool alphanumericOnly)
        {
            _input = input;
            _alphanumericOnly = alphanumericOnly;
            if (_input != null)
            {
                _input.restoreOriginalTextOnEscape = false;
                _input.onSelect.RemoveListener(OnInputSelected);
                _input.onSelect.AddListener(OnInputSelected);
                _input.onDeselect.RemoveListener(OnInputDeselected);
                _input.onDeselect.AddListener(OnInputDeselected);
                _input.onValueChanged.RemoveListener(OnInputValueChanged);
                _input.onValueChanged.AddListener(OnInputValueChanged);
            }
        }

        // 仅在渲染标签与输入文本不同步时输出诊断并去重, 避免每敲一键同步写盘卡顿
        private string _lastDiagLoggedText;
        private void OnInputValueChanged(string val)
        {
            if (_input == null || _input.textComponent == null) return;
            TMP_Text tc = _input.textComponent;
            if (tc.text == _input.text) return;
            string snapshot = (_input.text ?? "") + "|" + (tc.text ?? "");
            if (snapshot == _lastDiagLoggedText) return;
            _lastDiagLoggedText = snapshot;
            Rect r = tc.rectTransform.rect;
            PcsrLog.LogWarning("[PeakCSR] 输入框标签未同步 text=[" + (_input.text ?? "") + "] label=["
                + (tc.text ?? "") + "] labelRect=" + r.width.ToString("F1") + "x" + r.height.ToString("F1")
                + " pos=" + tc.rectTransform.anchoredPosition.ToString()
                + " active=" + tc.gameObject.activeInHierarchy + " alpha=" + tc.alpha.ToString("F2"));
        }

        private void OnInputSelected(string _)
        {
            ApplyImeMode();
        }

        private void OnInputDeselected(string _)
        {
            ClearImeMode();
            ReleaseModalTextFlag();
        }

        private bool CanClaimFocus()
        {
            if (_input == null || !_input.IsActive() || !_input.IsInteractable() || !_input.gameObject.activeInHierarchy)
                return false;
            if (PeakCsrPrompt.IsOpen || HandbookView.IsAnyOpen || InboxView.IsAnyOpen) return false;
            return true;
        }

        private void ApplyImeMode()
        {
            try
            {
                Input.imeCompositionMode = _alphanumericOnly ? IMECompositionMode.Off : IMECompositionMode.Auto;
            }
            catch { }
        }

        private void ClearImeMode()
        {
            try
            {
                if (Input.imeCompositionMode != IMECompositionMode.Auto) Input.imeCompositionMode = IMECompositionMode.Auto;
            }
            catch { }
        }

        private void SyncModalTextFlag(bool focused)
        {
            if (focused)
            {
                _modalTextFlagSet = true;
                ModalGuard.TextInputActive = true;
            }
            else
            {
                ReleaseModalTextFlag();
            }
        }

        private void ReleaseModalTextFlag()
        {
            if (!_modalTextFlagSet) return;
            _modalTextFlagSet = false;
            // 只撤掉自己置的位, 若原生聊天框也在打字则保持它设置的 true
            if (!LiveChatOverlay.TypingActive) ModalGuard.TextInputActive = false;
        }

        private void NoteEscapeIfFocused()
        {
            if (!Input.GetKeyDown(KeyCode.Escape)) return;
            if (_input == null) return;
            if (_input.isFocused || _wasFocused)
            {
                LastInputEscapeFrame = Time.frameCount;
                _wasFocused = false;
                ChatInputEscapeCapture.SuppressNextEscape();
            }
        }

        private void Update()
        {
            if (!CanClaimFocus())
            {
                ReleaseModalTextFlag();
                _wasFocused = false;
                return;
            }

            NoteEscapeIfFocused();

            if (Input.GetMouseButtonDown(0))
            {
                Vector2 local;
                RectTransform rt = (RectTransform)_input.transform;
                bool inside = RectTransformUtility.ScreenPointToLocalPointInRectangle(rt, Input.mousePosition, null, out local)
                    && rt.rect.Contains(local);

                if (inside)
                {
                    EventSystem es = EventSystem.current;
                    if (es != null) es.SetSelectedGameObject(_input.gameObject);
                    if (!_input.isFocused) _input.ActivateInputField();
                    ApplyImeMode();
                }
                else if (_input.isFocused)
                {
                    _input.DeactivateInputField();
                }
            }

            bool focused = _input.isFocused;
            SyncModalTextFlag(focused);
            if (focused) ApplyImeMode();
            _wasFocused = focused;
        }

        private void LateUpdate()
        {
            // TMP_InputField 在自身 Update 处理 Esc 关输入时可能早于或晚于本组件 Update, LateUpdate 再兜一次
            NoteEscapeIfFocused();
            if (_input != null && _wasFocused && !_input.isFocused)
            {
                _wasFocused = false;
                ReleaseModalTextFlag();
            }
        }

        private void OnDisable()
        {
            _wasFocused = false;
            ReleaseModalTextFlag();
            ClearImeMode();
        }

        private void OnDestroy()
        {
            ReleaseModalTextFlag();
        }
    }
}

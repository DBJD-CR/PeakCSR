using HarmonyLib;
using UnityEngine;

namespace PeakCSR
{
    // UI 按钮点击音
    //
    // 挂在 Button.Press() 而不是逐个 onClick.AddListener
    //
    // 过滤原版主菜单 / 暂停菜单 / 设置页, 不让 PCSR 的点击音污染游戏本体
    // 判据是"这个 Button 是否挂在 Pcsr* 根节点下", 与 UI 层的命名约定严格一致
    [HarmonyPatch(typeof(UnityEngine.UI.Button), "Press")]
    public static class PcsrSfxButtonPatch
    {
        // PCSR 所有窗口 / 弹层的根节点名前缀, 与源码中 new GameObject(...) 保持一致
        private static readonly string[] RootPrefixes =
        {
            "Pcsr",      // PcsrMenuRoot / PcsrPostRoot / PcsrProfileRoot / PcsrBoardRoot
                         // PcsrHistoryReportRoot / PcsrPromptRoot
        };

        public static void Prefix(UnityEngine.UI.Button __instance)
        {
            if (__instance == null) return;
            if (!IsPcsrButton(__instance.transform)) return;
            // 点击音必须极短, 连点时靠 AudioSource 池轮转, 不会互相打断
            PcsrSfx.Play(PcsrSfxId.UiClick);
        }

        // 向上找祖先, 只要有一层的名字以 Pcsr 开头就算自家的
        private static bool IsPcsrButton(Transform tf)
        {
            // 深度上限: Canvas 层级不会很深, 20 层足够, 也避免畸形树卡住
            int guard = 0;
            while (tf != null && guard < 20)
            {
                string name = tf.name;
                if (!string.IsNullOrEmpty(name))
                {
                    for (int i = 0; i < RootPrefixes.Length; i++)
                    {
                        if (name.StartsWith(RootPrefixes[i], System.StringComparison.Ordinal)) return true;
                    }
                }
                tf = tf.parent;
                guard++;
            }
            return false;
        }
    }
}

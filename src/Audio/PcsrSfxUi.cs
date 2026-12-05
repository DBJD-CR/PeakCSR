namespace PeakCSR
{
    // UI 开合音的统一出口
    public static class PcsrSfxUi
    {
        // 窗口打开: 只有在真的从"未显示"变成"显示"时才发声
        public static void Opened(bool wasVisible)
        {
            if (wasVisible) return;
            PcsrSfx.Play(PcsrSfxId.UiOpen);
        }

        // 窗口关闭: 同理, 已经关着就不再响
        public static void Closed(bool wasVisible)
        {
            if (!wasVisible) return;
            PcsrSfx.Play(PcsrSfxId.UiClose);
        }
    }
}

using System.Collections.Specialized;
using System.Diagnostics;

namespace QLaunch;

/// <summary>
/// 剪贴板读写全部交给独立的短命 STA 线程执行，并给每次操作加硬超时。
/// 读取是跨进程调用，数据由剪贴板持有者按需渲染，对方不响应时系统不给超时；
/// 剪贴板里躺着截图或文件列表时还要复制几十 MB 的 DIB，写入同理要做整份渲染。
/// 这些开销一旦落在 UI 线程上，窗口就停止处理消息，最终被系统判成挂起并强制结束。
/// </summary>
internal static class ClipboardHop
{
    internal const int ReadTimeoutMs = 1000;
    internal const int WriteTimeoutMs = 1500;

    /// <summary>剪贴板内容的一份拷贝，用于 Ctrl+C 取词之后的还原。</summary>
    internal readonly record struct Snapshot(string? Text, StringCollection? Files, Image? Image)
    {
        public bool IsEmpty => Text is null && Files is null && Image is null;
    }

    /// <summary>
    /// 抄一份当前剪贴板内容。超时返回 null：调用方据此放弃还原，
    /// 绝不能把"没读到"当成"本来是空的"，否则会把用户的剪贴板清掉。
    /// </summary>
    /// <param name="timeoutMs">最多等待的毫秒数。</param>
    /// <returns>剪贴板快照；超时或读取失败时为 null。</returns>
    public static Snapshot? Capture(int timeoutMs = ReadTimeoutMs)
    {
        string? text = null;
        StringCollection? files = null;
        Image? image = null;
        bool done = Run(() =>
        {
            text = Clipboard.ContainsText() ? Clipboard.GetText() : null;
            files = Clipboard.ContainsFileDropList() ? Clipboard.GetFileDropList() : null;
            image = Clipboard.ContainsImage() ? Clipboard.GetImage() : null;
        }, timeoutMs, "capture");
        return done ? new Snapshot(text, files, image) : null;
    }

    /// <summary>读剪贴板文本。超时、非文本或读取失败都返回 null。</summary>
    /// <param name="timeoutMs">最多等待的毫秒数。</param>
    /// <returns>剪贴板里的文本；不可用时为 null。</returns>
    public static string? ReadText(int timeoutMs = ReadTimeoutMs)
    {
        string? text = null;
        bool done = Run(() => text = Clipboard.ContainsText() ? Clipboard.GetText() : null, timeoutMs, "read");
        return done ? text : null;
    }

    /// <summary>把快照写回剪贴板；快照为空时清空剪贴板。</summary>
    /// <param name="snapshot">要还原的内容。</param>
    /// <param name="timeoutMs">最多等待的毫秒数。</param>
    /// <returns>true 表示已在超时前写完。</returns>
    public static bool Restore(Snapshot snapshot, int timeoutMs = WriteTimeoutMs)
    {
        if (snapshot.IsEmpty)
        {
            return Clear(timeoutMs);
        }
        return Run(() =>
        {
            DataObject data = new();
            if (snapshot.Text is not null)
            {
                data.SetData(DataFormats.UnicodeText, snapshot.Text);
            }
            if (snapshot.Files is not null)
            {
                data.SetData(DataFormats.FileDrop, snapshot.Files.Cast<string>().ToArray());
            }
            if (snapshot.Image is not null)
            {
                data.SetData(DataFormats.Bitmap, snapshot.Image);
            }
            Clipboard.SetDataObject(data, true);
        }, timeoutMs, "restore");
    }

    public static bool Clear(int timeoutMs = WriteTimeoutMs) => Run(Clipboard.Clear, timeoutMs, "clear");

    public static bool WriteText(string text, int timeoutMs = WriteTimeoutMs) =>
        Run(() => Clipboard.SetText(text), timeoutMs, "write");

    /// <summary>
    /// 在新开的 STA 线程上跑一次剪贴板操作。必须 STA：OLE 剪贴板要求单线程单元，
    /// MTA 线程上 OleInitialize 直接失败。
    /// </summary>
    /// <param name="work">剪贴板操作。</param>
    /// <param name="timeoutMs">最多等待的毫秒数。</param>
    /// <param name="label">日志标签。</param>
    /// <returns>true 表示在超时前完成。</returns>
    private static bool Run(Action work, int timeoutMs, string label)
    {
        bool failed = false;
        Thread thread = new(() =>
        {
            try
            {
                work();
            }
            catch (Exception e)
            {
                // 超时被放弃的线程仍可能跑到这里，不能让它把进程带走
                failed = true;
                Debug.WriteLine($"[clipboard] {label} 失败: {e.Message}");
            }
        })
        {
            IsBackground = true,
            Name = $"qlaunch-clipboard-{label}"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        if (thread.Join(timeoutMs))
        {
            return !failed;
        }
        Diag.Note($"剪贴板 {label} 超过 {timeoutMs}ms 未返回，放弃等待");
        return false;
    }
}

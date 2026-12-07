using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace QLaunch;

/// <summary>
/// 留痕：未处理异常、UI 线程长时间不响应、以及卡住时的线程转储都落在 %APPDATA%\QLaunch。
/// 托盘程序挂起时没有窗口可看，事后只能靠这些记录还原卡在哪一步、卡在哪个调用里。
/// </summary>
internal static class Diag
{
    private const long MaxBytes = 256 * 1024;
    private const int MiniDumpNormal = 0x00000000;

    private static readonly object Gate = new();
    private static readonly string DataDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "QLaunch");
    private static readonly string LogFile = Path.Combine(DataDir, "diag.log");

    private static volatile string _phase = "启动";
    private static long _ping;
    private static long _echo;

    /// <summary>标记当前进行到的阶段，卡顿记录会带上它。</summary>
    /// <param name="phase">阶段名。</param>
    /// <returns>无返回值。</returns>
    public static void Phase(string phase) => _phase = phase;

    public static void Note(string message) => Write("note", message);

    public static void Error(string source, Exception? e) =>
        Write("error", $"{source}: {e?.GetType().FullName} {e?.Message}{Environment.NewLine}{e?.StackTrace}");

    /// <summary>
    /// 后台每秒投一次消息给 UI 线程；1.2 秒还没被处理，说明消息循环被同步调用占住了。
    /// 记录里带上阶段名，下一份日志就能直接指向具体的阻塞点。
    /// </summary>
    /// <param name="host">承载 UI 线程消息循环的窗口。</param>
    /// <returns>无返回值。</returns>
    public static void WatchUiThread(Control host)
    {
        Thread thread = new(() =>
        {
            int stalls = 0;
            while (true)
            {
                Thread.Sleep(1000);
                if (host.IsDisposed)
                {
                    return;
                }
                long tick = Interlocked.Increment(ref _ping);
                try
                {
                    host.BeginInvoke(new Action(() => Interlocked.Exchange(ref _echo, tick)));
                }
                catch (Exception)
                {
                    // 看门狗线程抛出去会直接结束进程，任何窗口状态异常都只当作这次没ping成功
                    continue;
                }
                Thread.Sleep(1200);
                if (Interlocked.Read(ref _echo) != tick)
                {
                    stalls++;
                    Write("stall", $"UI 线程 1.2s 未处理消息，当前阶段: {_phase}（连续第 {stalls} 次）");
                    if (stalls == 2)
                    {
                        // 阶段名只能指到函数，抓一份转储才能看到真正卡住的调用
                        CaptureStallDump();
                    }
                    continue;
                }
                stalls = 0;
            }
        })
        {
            IsBackground = true,
            Name = "qlaunch-watchdog"
        };
        thread.Start();
    }

    /// <summary>
    /// 给当前进程写一份小转储。只带线程栈，几百 KB，能在被系统结束之前落盘。
    /// </summary>
    /// <returns>无返回值。</returns>
    private static void CaptureStallDump()
    {
        string file = Path.Combine(DataDir, "stall.dmp");
        try
        {
            using Process self = Process.GetCurrentProcess();
            using FileStream stream = new(file, FileMode.Create, FileAccess.Write, FileShare.None);
            bool ok = MiniDumpWriteDump(self.Handle, (uint)self.Id,
                stream.SafeFileHandle.DangerousGetHandle(), MiniDumpNormal, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            Write("dump", ok ? $"已写出 {file}" : $"写转储失败，错误码 {Marshal.GetLastWin32Error()}");
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException
            or DllNotFoundException or EntryPointNotFoundException or InvalidOperationException)
        {
            Debug.WriteLine($"[diag] 写转储失败: {e.Message}");
        }
    }

    [DllImport("dbghelp.dll", SetLastError = true)]
    private static extern bool MiniDumpWriteDump(IntPtr hProcess, uint processId, IntPtr hFile, int dumpType,
        IntPtr exceptionParam, IntPtr userStreamParam, IntPtr callbackParam);

    private static void Write(string kind, string message)
    {
        string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} [{kind}] {message}{Environment.NewLine}";
        lock (Gate)
        {
            try
            {
                FileInfo file = new(LogFile);
                if (file.Exists && file.Length > MaxBytes)
                {
                    File.Move(LogFile, LogFile + ".1", overwrite: true);
                }
                Directory.CreateDirectory(Path.GetDirectoryName(LogFile)!);
                File.AppendAllText(LogFile, line, Encoding.UTF8);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Debug.WriteLine($"[diag] 写日志失败: {e.Message}");
            }
        }
    }
}

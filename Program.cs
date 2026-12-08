using System;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace TierHatch;

internal static class Program
{
    private static Mutex? instanceMutex;

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc callback, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder text, int maxCount);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private static IntPtr panelHandle;

    private static bool MatchPanel(IntPtr hWnd, IntPtr lParam)
    {
        var text = new StringBuilder(256);
        GetWindowText(hWnd, text, text.Capacity);
        if (!string.Equals(text.ToString(), AppText.Text("app.name"), StringComparison.Ordinal))
        {
            return true;
        }

        panelHandle = hWnd;
        return false;
    }

    [STAThread]
    private static void Main()
    {
        // 一个图标一个进程：第二个实例只负责把已有的面板叫到前面，然后立即退出。
        instanceMutex = new Mutex(true, @"Local\TierHatch.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            // 首选：通知第一个实例自己把面板显示出来（跨进程只能发信号，不能直接调窗体）。
            try
            {
                using var activate = EventWaitHandle.OpenExisting(@"Local\TierHatch.Activate");
                activate.Set();
                return;
            }
            catch
            {
            }

            // 兜底：第一实例还没准备好监听时，直接把已有窗口点亮。
            panelHandle = IntPtr.Zero;
            var callback = new EnumWindowsProc(MatchPanel);
            EnumWindows(callback, IntPtr.Zero);
            GC.KeepAlive(callback);

            if (panelHandle != IntPtr.Zero)
            {
                ShowWindow(panelHandle, 5);
                SetForegroundWindow(panelHandle);
            }
            return;
        }

        // 必须赶在读取配置之前搬家，否则第一版启动会去旧目录找 config.json 并新建一份空的。
        AppMigration.RunOnce();
        Diag.Write($"app start pid={Environment.ProcessId} exe={Application.ExecutablePath}");

        // 托盘程序不该因为某个回调抛异常就整个消失：记日志、继续跑。
        Application.ThreadException += (_, e) => Diag.Write($"ui exception: {e.Exception}");
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Diag.Write($"fatal: {e.ExceptionObject}");

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.Run(new TrayAppContext());

        instanceMutex.ReleaseMutex();
        GC.KeepAlive(instanceMutex);
    }
}

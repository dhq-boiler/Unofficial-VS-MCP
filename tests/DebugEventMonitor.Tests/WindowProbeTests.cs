using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using VsMcp.Extension.Tools;

internal static class WindowProbeTests
{
    private const uint WmNull = 0;
    private const uint WmQuit = 0x0012;
    private const uint PausePump = 0x8000;
    private const uint ProbeFlags = 0x23;
    private const int ErrorTimeout = 1460;

    internal static void DispatcherWait()
    {
        var probe = new WindowProbe { Responded = true };
        Require(probe.Responsive, "An unavailable automation provider is not evidence of a hang.");
        probe.AutomationResponded = false;
        Require(!probe.Responsive, "A UIA timeout should count even when WM_NULL succeeds.");
        var facts = probe.ProbeFacts(null);
        Require((bool)facts["windowResponded"] && !(bool)facts["automationResponded"],
            "Incident facts should distinguish the two responses.");
        probe.AutomationResponded = true;
        Require(probe.Responsive, "A responsive dispatcher should allow recovery.");
        probe.Responded = false;
        Require(!probe.Responsive, "A window timeout alone should still count.");
    }

    internal static void CpuSamples()
    {
        var earlier = new WindowProbe { Identity = "target", Timestamp = Stopwatch.Frequency, CpuMs = 100 };
        var later = new WindowProbe { Identity = "target", Timestamp = 3 * Stopwatch.Frequency, CpuMs = 1700 };
        Require(later.CpuSince(earlier) == 80, "1600 CPU milliseconds over two seconds should be 80% of one core.");
        Require(later.CpuSince(null) == null, "A first observation should have no CPU estimate.");
        Require(earlier.CpuSince(later) == null, "A reversed timestamp should produce no estimate.");
        Require(later.CpuSince(later) == null, "An identical timestamp should produce no estimate.");
        earlier.Identity = "different window";
        Require(later.CpuSince(earlier) == null, "A window change should discard the previous CPU sample.");
        earlier.Identity = later.Identity;
        earlier.CpuMs = null;
        Require(later.CpuSince(earlier) == null, "An unavailable previous CPU sample should produce no estimate.");
        earlier.CpuMs = 100;
        later.CpuMs = null;
        Require(later.CpuSince(earlier) == null, "An unavailable current CPU sample should produce no estimate.");
    }

    internal static void HiddenWindowResponses()
    {
        var method = typeof(WindowProbe).GetMethod("SendMessageTimeout", BindingFlags.NonPublic | BindingFlags.Static);
        var send = (SendProbe)Delegate.CreateDelegate(typeof(SendProbe), method);
        var timeout = (uint)new WindowProbe().ProbeFacts(null)["probeTimeoutMs"];
        using var pumping = new ManualResetEventSlim();
        using var paused = new ManualResetEventSlim();
        using var resume = new ManualResetEventSlim();
        var ready = new TaskCompletionSource<IntPtr>(TaskCreationOptions.RunContinuationsAsynchronously);
        uint threadId = 0;
        var worker = new Thread(() =>
        {
            threadId = GetCurrentThreadId();
            var hwnd = CreateWindowExW(0, "STATIC", null, 0, 0, 0, 1, 1, new IntPtr(-3),
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
            {
                ready.SetException(new Win32Exception());
                return;
            }

            try
            {
                ready.SetResult(hwnd);
                pumping.Set();
                while (GetMessageW(out var message, IntPtr.Zero, 0, 0) > 0)
                {
                    if (message.Id == PausePump)
                    {
                        paused.Set();
                        if (!resume.Wait(10000))
                            break;
                        pumping.Set();
                    }
                }
            }
            finally
            {
                DestroyWindow(hwnd);
            }
        })
        { IsBackground = true };
        worker.Start();

        try
        {
            Require(ready.Task.Wait(5000), "The message-only window should be created.");
            var hwnd = ready.Task.GetAwaiter().GetResult();
            Require(pumping.Wait(5000), "The message pump should start.");
            Require(!IsWindowVisible(hwnd), "The probe target should remain invisible.");
            using var process = Process.GetCurrentProcess();
            Require(WindowProbe.Sample(process.Id) == null,
                "A message-only window should not be selected as the process main window.");
            Require(send(hwnd, WmNull, UIntPtr.Zero, IntPtr.Zero, ProbeFlags, timeout, out _) != IntPtr.Zero,
                "WM_NULL should complete while the window pump is running.");

            pumping.Reset();
            if (!PostThreadMessageW(threadId, PausePump, UIntPtr.Zero, IntPtr.Zero))
                throw new Win32Exception();
            Require(paused.Wait(5000), "The test window should pause its message pump.");
            var result = send(hwnd, WmNull, UIntPtr.Zero, IntPtr.Zero, ProbeFlags, timeout, out _);
            var error = Marshal.GetLastWin32Error();
            Require(result == IntPtr.Zero && error == ErrorTimeout,
                $"WM_NULL should time out while the pump is paused. Result: {result}, error: {error}.");

            resume.Set();
            Require(pumping.Wait(5000), "The message pump should resume.");
            Require(send(hwnd, WmNull, UIntPtr.Zero, IntPtr.Zero, ProbeFlags, timeout, out _) != IntPtr.Zero,
                "WM_NULL should complete again after the pump resumes.");
        }
        finally
        {
            resume.Set();
            if (threadId != 0)
                PostThreadMessageW(threadId, WmQuit, UIntPtr.Zero, IntPtr.Zero);
            Require(worker.Join(5000), "The window owner thread should exit and destroy its window.");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    private delegate IntPtr SendProbe(IntPtr hwnd, uint message, UIntPtr wParam, IntPtr lParam, uint flags,
        uint timeout, out UIntPtr result);

    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        internal IntPtr Hwnd;
        internal uint Id;
        internal UIntPtr WParam;
        internal IntPtr LParam;
        internal uint Time;
        internal int X;
        internal int Y;
        internal uint Private;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string title, uint style,
        int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr parameter);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetMessageW(out Message message, IntPtr window, uint minMessage, uint maxMessage);

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool PostThreadMessageW(uint threadId, uint message, UIntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern uint GetCurrentThreadId();
}

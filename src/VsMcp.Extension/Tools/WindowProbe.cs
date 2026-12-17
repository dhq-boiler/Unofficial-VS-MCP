using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;

namespace VsMcp.Extension.Tools
{
    internal sealed class WindowProbe
    {
        internal string Identity;
        internal int Pid;
        internal uint Tid;
        internal IntPtr Hwnd;
        internal bool Responded;
        internal bool? AutomationResponded;
        internal bool Responsive => Responded && AutomationResponded != false;
        internal long Timestamp;
        internal double? CpuMs;
        private long _startTicks;

        [DllImport("user32.dll", SetLastError = true)]
        private static extern IntPtr SendMessageTimeout(IntPtr window, uint message, UIntPtr wParam,
            IntPtr lParam, uint flags, uint timeout, out UIntPtr result);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint pid);

        [DllImport("user32.dll")]
        private static extern bool IsHungAppWindow(IntPtr window);

        [DllImport("kernel32.dll")]
        private static extern void SetLastError(uint error);

        internal static WindowProbe Sample(int pid)
        {
            using (var p = Process.GetProcessById(pid))
            {
                var window = p.MainWindowHandle;
                if (window == IntPtr.Zero) return null;
                uint tid = GetWindowThreadProcessId(window, out uint owner);
                if (tid == 0 || owner != pid) return null;
                long start = p.StartTime.ToUniversalTime().Ticks;
                // WM_NULL checks the window's message pump without injecting input.
                SetLastError(0);
                bool responded = SendMessageTimeout(window, 0, UIntPtr.Zero, IntPtr.Zero, 0x23, 350, out _) != IntPtr.Zero;
                int error = Marshal.GetLastWin32Error();
                if (!responded && error != 1460 && !(error == 0 && IsHungAppWindow(window))) return null;
                if (p.HasExited || GetWindowThreadProcessId(window, out owner) != tid || owner != pid) return null;
                var sample = new WindowProbe
                {
                    Pid = pid, Tid = tid, Hwnd = window, Responded = responded, _startTicks = start,
                    Timestamp = Stopwatch.GetTimestamp(), Identity = $"{pid}/{start}/{window}/{tid}"
                };
                try { sample.CpuMs = p.TotalProcessorTime.TotalMilliseconds; } catch (Win32Exception) { }
                return sample;
            }
        }

        internal double? CpuSince(WindowProbe previous)
        {
            if (previous?.Identity != Identity || Timestamp <= previous.Timestamp) return null;
            return 0.1 * (CpuMs - previous.CpuMs) * Stopwatch.Frequency / (Timestamp - previous.Timestamp);
        }

        internal JObject ProbeFacts(double? cpu) => new JObject
            {
                ["processId"] = Pid, ["windowThreadId"] = Tid, ["windowHandle"] = Hwnd.ToInt64(),
                ["windowResponded"] = Responded, ["probeTimeoutMs"] = 350, ["processCpuCorePercent"] = cpu,
                ["automationResponded"] = AutomationResponded, ["automationTimeoutMs"] = 500
            };

        internal JObject Evidence(double? cpu)
        {
            var facts = ProbeFacts(cpu);
            try
            {
                using (var process = Process.GetProcessById(Pid))
                {
                    if (process.StartTime.ToUniversalTime().Ticks != _startTicks ||
                        GetWindowThreadProcessId(Hwnd, out uint owner) != Tid || owner != Pid || process.HasExited)
                        throw new InvalidOperationException("Original window or process is gone.");
                    var threads = process.Threads;
                    try
                    {
                        var thread = threads.Cast<ProcessThread>().FirstOrDefault(t => t.Id == Tid);
                        if (thread != null)
                        {
                            var state = thread.ThreadState;
                            facts["windowThreadState"] = state.ToString();
                            if (state == ThreadState.Wait) facts["windowThreadWaitReason"] = thread.WaitReason.ToString();
                        }
                    }
                    finally { foreach (ProcessThread thread in threads) thread.Dispose(); }
                    facts["waitChain"] = WaitChain(Tid);
                }
            }
            catch (Exception ex) { facts["samplingError"] = ex.Message; }
            return facts;
        }

        // WAITCHAIN_NODE_INFO's largest union arm is WCHAR[128], LARGE_INTEGER, BOOL and alignment padding.
        [StructLayout(LayoutKind.Explicit, Size = 280)]
        private struct WaitNode
        {
            [FieldOffset(0)] public int Type;
            [FieldOffset(4)] public int Status;
            [FieldOffset(8)] public uint ProcessId;
            [FieldOffset(12)] public uint ThreadId;
        }

        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern IntPtr OpenThreadWaitChainSession(uint flags, IntPtr callback);
        [DllImport("advapi32.dll")]
        private static extern void CloseThreadWaitChainSession(IntPtr session);
        [DllImport("advapi32.dll", SetLastError = true)]
        private static extern bool GetThreadWaitChain(IntPtr session, UIntPtr context, uint flags, uint tid,
            ref uint count, [Out, MarshalAs(UnmanagedType.LPArray, SizeConst = 16)] WaitNode[] nodes, out bool cycle);

        private static JObject WaitChain(uint tid)
        {
            var session = OpenThreadWaitChainSession(0, IntPtr.Zero);
            if (session == IntPtr.Zero) throw new Win32Exception();
            try
            {
                uint count = 16;
                var nodes = new WaitNode[count];
                if (!GetThreadWaitChain(session, UIntPtr.Zero, 1, tid, ref count, nodes, out bool cycle))
                    throw new Win32Exception();
                var chain = new JArray();
                foreach (var node in nodes.Take((int)count))
                {
                    var entry = new JObject { ["objectType"] = node.Type, ["objectStatus"] = node.Status };
                    if (node.Type == 8)
                    {
                        entry["processId"] = node.ProcessId;
                        entry["threadId"] = node.ThreadId;
                    }
                    chain.Add(entry);
                }
                return new JObject { ["cycle"] = cycle, ["nodes"] = chain };
            }
            finally { CloseThreadWaitChainSession(session); }
        }
    }
}

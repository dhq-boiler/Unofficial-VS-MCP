using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace VsMcp.Extension.Services
{
    public static class FocusAuditor
    {
        public sealed class FocusEvent
        {
            public DateTime Timestamp { get; set; }
            public bool VisualStudioForeground { get; set; }
            public bool FocusGuardWasOn { get; set; }
        }

        public const int MaxEvents = 500;
        private static readonly object Sync = new object();
        private static readonly Queue<FocusEvent> Events = new Queue<FocusEvent>();
        private static Timer _timer;
        private static bool? _previous;
        private static long _total;

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

        public static bool Enabled { get { lock (Sync) return _timer != null; } }

        public static void SetEnabled(bool enabled)
        {
            lock (Sync)
            {
                if (enabled == (_timer != null)) return;
                if (enabled)
                {
                    using (var process = Process.GetCurrentProcess())
                        _timer = new Timer(Sample, (uint)process.Id, 0, 100);
                }
                else
                {
                    _timer.Dispose();
                    _timer = null;
                    _previous = null;
                }
            }
        }

        private static void Sample(object state)
        {
            lock (Sync)
            {
                if (_timer == null) return;
                var hwnd = GetForegroundWindow();
                if (hwnd == IntPtr.Zero || GetWindowThreadProcessId(hwnd, out uint pid) == 0) return;
                bool current = pid == (uint)state;
                if (_previous.HasValue && _previous != current)
                {
                    if (Events.Count == MaxEvents) Events.Dequeue();
                    Events.Enqueue(new FocusEvent { Timestamp = DateTime.UtcNow, VisualStudioForeground = current, FocusGuardWasOn = FocusGuard.Enabled });
                    _total++;
                }
                _previous = current;
            }
        }

        public static (long total, IReadOnlyList<FocusEvent> events) ReadRecent(int limit)
        {
            lock (Sync) return (_total, Events.Skip(Math.Max(0, Events.Count - limit)).ToArray());
        }

        public static void Clear()
        {
            lock (Sync) Events.Clear();
        }
    }
}

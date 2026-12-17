using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace VsMcp.Shared
{
    public sealed class DebugStopEvent
    {
        public string Kind { get; }
        public string Reason { get; }

        public DebugStopEvent(string kind, string reason)
        {
            Kind = kind;
            Reason = reason;
        }
    }

    public sealed class DebugEventMonitor
    {
        private readonly object _gate = new object();
        private DebugStopEvent _current;
        private DebugStopEvent _hang;

        public void SetHang(DebugStopEvent item)
        {
            lock (_gate)
            {
                _hang = item;
                if (item != null) Published?.Invoke(item);
            }
        }
        private event Action<DebugStopEvent> Published;

        public void Resume()
        {
            lock (_gate) _current = null;
        }

        public bool IsCurrent(DebugStopEvent item)
        {
            lock (_gate) return ReferenceEquals(_current, item);
        }

        public void Publish(DebugStopEvent item)
        {
            lock (_gate)
            {
                _current = item;
                Published?.Invoke(item);
            }
        }

        public async Task<DebugStopEvent> WaitAsync(ISet<string> kinds, int timeoutMs)
        {
            if (timeoutMs < 0 || timeoutMs > 60000) throw new ArgumentOutOfRangeException(nameof(timeoutMs));
            var completion = new TaskCompletionSource<DebugStopEvent>(TaskCreationOptions.RunContinuationsAsynchronously);
            void Observe(DebugStopEvent item)
            {
                if (kinds.Contains(item.Kind)) completion.TrySetResult(item);
            }
            lock (_gate)
            {
                if (_current != null && kinds.Contains(_current.Kind)) return _current;
                if (_hang != null && kinds.Contains(_hang.Kind)) return _hang;
                if (timeoutMs == 0) return null;
                Published += Observe;
            }
            try
            {
                using (var timeout = new CancellationTokenSource(timeoutMs))
                using (timeout.Token.Register(() => completion.TrySetResult(null)))
                    return await completion.Task.ConfigureAwait(false);
            }
            finally
            {
                lock (_gate) Published -= Observe;
            }
        }
    }
}

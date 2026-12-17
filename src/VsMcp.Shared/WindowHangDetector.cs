using System;

namespace VsMcp.Shared
{
    public enum HangTransition { None, Detected, Recovered }

    public sealed class WindowHangDetector
    {
        private string _target;
        private long _firstSeen;
        private long? _firstTimeout;
        private long _lastSample;
        public int TimeoutSamples { get; private set; }
        public long TimeoutSpanMs => _firstTimeout.HasValue ? _lastSample - _firstTimeout.Value : 0;
        public bool IsHanging { get; private set; }

        public void Reset()
        {
            _target = null;
            _firstTimeout = null;
            TimeoutSamples = 0;
            IsHanging = false;
        }

        public HangTransition Observe(string target, long elapsedMs, bool responded)
        {
            if (_target != target || target == null)
            {
                Reset();
                _target = target;
                _firstSeen = elapsedMs;
            }
            if (!IsHanging && elapsedMs - _lastSample > 5000)
            {
                _firstTimeout = null;
                TimeoutSamples = 0;
            }
            _lastSample = elapsedMs;
            if (target == null || elapsedMs - _firstSeen < 5000) return HangTransition.None;
            if (responded)
            {
                var recovered = IsHanging;
                IsHanging = false;
                _firstTimeout = null;
                TimeoutSamples = 0;
                return recovered ? HangTransition.Recovered : HangTransition.None;
            }
            TimeoutSamples++;
            if (!_firstTimeout.HasValue) _firstTimeout = elapsedMs;
            if (IsHanging || elapsedMs - _firstTimeout.Value < 3000) return HangTransition.None;
            IsHanging = true;
            return HangTransition.Detected;
        }

        public static string Interpret(bool? waitCycle, double? cpuCorePercent)
        {
            if (waitCycle == true) return "The observed wait cycle suggests a deadlock involving the window thread.";
            if (cpuCorePercent >= 80) return "CPU-intensive work in the process is possible. The sample does not identify the executing thread.";
            return "The window thread may be blocked or busy. The cause is undetermined.";
        }
    }
}

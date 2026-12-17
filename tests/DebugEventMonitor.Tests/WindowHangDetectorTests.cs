using System;
using VsMcp.Shared;

using static VsMcp.Shared.HangTransition;

internal static class WindowHangDetectorTests
{
    internal static void DetectionThresholds()
    {
        var detector = new WindowHangDetector();
        Observe(detector, 0, None, 0, 0);
        Observe(detector, 4999, None, 0, 0);
        Observe(detector, 5000, None, 1, 0);
        Observe(detector, 5001, None, 2, 1);
        Observe(detector, 7999, None, 3, 2999);
        Observe(detector, 8000, Detected, 4, 3000, hanging: true);
        Observe(detector, 8001, None, 5, 3001, hanging: true);
    }

    internal static void ResponseInterruptsStreak()
    {
        var detector = new WindowHangDetector();
        Observe(detector, 0, None, 0, 0, responded: true);
        Observe(detector, 5000, None, 1, 0);
        Observe(detector, 7999, None, 2, 2999);
        Observe(detector, 8000, None, 0, 0, responded: true);
        Observe(detector, 8001, None, 1, 0);
        Observe(detector, 11000, None, 2, 2999);
        Observe(detector, 11001, None, 0, 0, responded: true);
    }

    internal static void SamplingGap()
    {
        foreach (var gap in new[] { 4999, 5000, 5001 })
        {
            var detector = new WindowHangDetector();
            Observe(detector, 0, None, 0, 0);
            Observe(detector, 5000, None, 1, 0);
            if (gap <= 5000)
            {
                Observe(detector, 5000 + gap, Detected, 2, gap, hanging: true);
            }
            else
            {
                Observe(detector, 5000 + gap, None, 1, 0);
                Observe(detector, 7999 + gap, None, 2, 2999);
                Observe(detector, 8000 + gap, Detected, 3, 3000, hanging: true);
            }
        }
    }

    internal static void DetectionAndRecoveryAreDistinct()
    {
        var detector = new WindowHangDetector();
        Observe(detector, 0, None, 0, 0);
        Observe(detector, 5000, None, 1, 0);
        Observe(detector, 8000, Detected, 2, 3000, hanging: true);
        Observe(detector, 15000, None, 3, 10000, hanging: true);
        Observe(detector, 15001, Recovered, 0, 0, responded: true);
        Observe(detector, 15002, None, 0, 0, responded: true);
        Observe(detector, 15003, None, 1, 0);
        Observe(detector, 18002, None, 2, 2999);
        Observe(detector, 18003, Detected, 3, 3000, hanging: true);
    }

    internal static void TargetChanges()
    {
        foreach (var nextTarget in new[] { null, "replacement" })
        {
            var detector = new WindowHangDetector();
            Observe(detector, 0, None, 0, 0);
            Observe(detector, 5000, None, 1, 0);
            Observe(detector, 8000, Detected, 2, 3000, hanging: true);
            Observe(detector, 8001, None, 0, 0, target: nextTarget);
            Observe(detector, 12000, None, 0, 0, target: nextTarget);

            var target = nextTarget ?? "original";
            var firstSeen = nextTarget == null ? 12001 : 8001;
            if (nextTarget == null)
                Observe(detector, firstSeen, None, 0, 0, target: target);
            Observe(detector, firstSeen + 4999, None, 0, 0, target: target);
            Observe(detector, firstSeen + 5000, None, 1, 0, target: target);
            Observe(detector, firstSeen + 8000, Detected, 2, 3000, target: target, hanging: true);
        }
    }

    internal static void ResetRestartsObservation()
    {
        var detector = new WindowHangDetector();
        Observe(detector, 0, None, 0, 0);
        Observe(detector, 5000, None, 1, 0);
        Observe(detector, 7999, None, 2, 2999);
        detector.Reset();
        Observe(detector, 8000, None, 0, 0);
        Observe(detector, 12999, None, 0, 0);
        Observe(detector, 13000, None, 1, 0);
        Observe(detector, 16000, Detected, 2, 3000, hanging: true);
        detector.Reset();
        Observe(detector, 16001, None, 0, 0, responded: true);
    }

    internal static void Inference()
    {
        const string deadlock = "The observed wait cycle suggests a deadlock involving the window thread.";
        const string busy = "CPU-intensive work in the process is possible. The sample does not identify the executing thread.";
        const string unknown = "The window thread may be blocked or busy. The cause is undetermined.";

        var cases = new (double? Cpu, string WithCycle, string WithoutKnownCycle)[]
        {
            (null, deadlock, unknown),
            (0, deadlock, unknown),
            (79.99, deadlock, unknown),
            (80, deadlock, busy),
            (80.01, deadlock, busy),
            (160, deadlock, busy)
        };

        foreach (var (cpu, withCycle, withoutKnownCycle) in cases)
        {
            foreach (bool? cycle in new bool?[] { null, false, true })
            {
                var expected = cycle == true ? withCycle : withoutKnownCycle;
                var actual = WindowHangDetector.Interpret(cycle, cpu);
                if (actual != expected)
                    throw new InvalidOperationException($"Wait cycle {cycle}, CPU {cpu}: expected '{expected}', got '{actual}'.");
            }
        }
    }

    private static void Observe(WindowHangDetector detector, long timestamp, HangTransition transition, int samples,
        long span, bool responded = false, string target = "original", bool hanging = false)
    {
        var actual = detector.Observe(target, timestamp, responded);
        if (actual != transition || detector.TimeoutSamples != samples ||
            detector.TimeoutSpanMs != span || detector.IsHanging != hanging)
        {
            throw new InvalidOperationException(
                $"At {timestamp} ms for '{target}' (responded: {responded}), expected {transition}, " +
                $"{samples} timeouts over {span} ms and IsHanging={hanging}. Got {actual}, " +
                $"{detector.TimeoutSamples} timeouts over {detector.TimeoutSpanMs} ms and IsHanging={detector.IsHanging}.");
        }
    }
}

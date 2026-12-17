using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using VsMcp.Shared;

const int waitTimeoutMs = 5000;

await Check("An existing matching stop is visible to every caller", async () =>
{
    var monitor = new DebugEventMonitor();
    var stop = new DebugStopEvent("breakpoint", "dbgEventReasonBreakpoint");
    monitor.Publish(stop);

    var wait = monitor.WaitAsync(Kinds("breakpoint"), 0);
    Require(wait.IsCompleted, "A matching stop should be returned synchronously.");
    Require(ReferenceEquals(await wait, stop), "The first caller should see the current stop.");
    Require(ReferenceEquals(await monitor.WaitAsync(Kinds("exception", "breakpoint"), 60000), stop),
        "Another caller should see the same stop at the maximum supported timeout.");
});

await Check("Resuming invalidates the old stop and preserves an active wait", async () =>
{
    var monitor = new DebugEventMonitor();
    var first = new DebugStopEvent("breakpoint", "dbgEventReasonBreakpoint");
    monitor.Publish(first);
    Require(monitor.IsCurrent(first), "The first stop should be current.");

    var wait = monitor.WaitAsync(Kinds("exception"), waitTimeoutMs);
    monitor.Resume();
    Require(!monitor.IsCurrent(first), "Resume should invalidate the first stop.");
    var zeroTimeout = monitor.WaitAsync(Kinds("breakpoint"), 0);
    Require(zeroTimeout.IsCompleted, "A zero-timeout wait with no current stop should complete synchronously.");
    Require(await zeroTimeout == null, "A new wait should not see the old stop.");
    Require(!wait.IsCompleted, "Resume should leave the pending wait active.");

    var next = new DebugStopEvent("exception", "dbgEventReasonExceptionThrown");
    monitor.Publish(next);
    Require(ReferenceEquals(await wait, next), "The wait should see the stop after resuming.");
});

await Check("Parallel waits receive matching events independently", async () =>
{
    var monitor = new DebugEventMonitor();
    var breakpointWait = monitor.WaitAsync(Kinds("breakpoint"), waitTimeoutMs);
    var exceptionWait = monitor.WaitAsync(Kinds("exception"), waitTimeoutMs);
    var eitherWait = monitor.WaitAsync(Kinds("breakpoint", "exception"), waitTimeoutMs);

    monitor.Publish(new DebugStopEvent("step", "dbgEventReasonStep"));
    Require(!breakpointWait.IsCompleted && !exceptionWait.IsCompleted && !eitherWait.IsCompleted,
        "A nonmatching event should leave all waits active.");

    var breakpoint = new DebugStopEvent("breakpoint", "dbgEventReasonBreakpoint");
    monitor.Publish(breakpoint);
    var matched = await Task.WhenAll(breakpointWait, eitherWait);
    Require(ReferenceEquals(matched[0], breakpoint) && ReferenceEquals(matched[1], breakpoint),
        "Both matching callers should receive the same published event.");
    Require(!exceptionWait.IsCompleted, "A breakpoint should not complete an exception-only wait.");

    var exception = new DebugStopEvent("exception", "dbgEventReasonExceptionNotHandled");
    monitor.Publish(exception);
    Require(ReferenceEquals(await exceptionWait, exception), "The exception-only wait should receive the exception.");
    Require(!monitor.IsCurrent(breakpoint), "A later stop should replace an earlier stop.");
    Require(await monitor.WaitAsync(Kinds("breakpoint"), 0) == null,
        "A new wait should not receive the displaced breakpoint.");
});

await Check("Identical event values at a later stop do not make the old stop current", () =>
{
    var monitor = new DebugEventMonitor();
    var first = new DebugStopEvent("breakpoint", "dbgEventReasonBreakpoint");
    var second = new DebugStopEvent(first.Kind, first.Reason);
    monitor.Publish(first);
    monitor.Publish(second);

    Require(!monitor.IsCurrent(first), "Stale diagnostics must be rejected even when the new stop has the same reason.");
    Require(monitor.IsCurrent(second), "The latest stop should be current.");
    return Task.CompletedTask;
});

await Check("Process exit and session end are independently filterable", async () =>
{
    var monitor = new DebugEventMonitor();
    monitor.Publish(new DebugStopEvent("breakpoint", "dbgEventReasonBreakpoint"));
    var exitWait = monitor.WaitAsync(Kinds("process_exit"), waitTimeoutMs);
    var sessionEndWait = monitor.WaitAsync(Kinds("session_end"), waitTimeoutMs);

    var exit = new DebugStopEvent("process_exit", "dbgEventReasonEndProgram");
    monitor.Publish(exit);
    Require(ReferenceEquals(await exitWait, exit), "The process-exit wait should receive the exit event.");
    Require(!sessionEndWait.IsCompleted, "Process exit should not complete a session-end-only wait.");
    Require(await monitor.WaitAsync(Kinds("breakpoint"), 0) == null, "Exit should displace the previous stop.");

    monitor.Resume();
    Require(!monitor.IsCurrent(exit), "Starting execution again should invalidate the previous exit.");
    var sessionEnd = new DebugStopEvent("session_end", "dbgEventReasonStopDebugging");
    monitor.Publish(sessionEnd);
    Require(ReferenceEquals(await sessionEndWait, sessionEnd), "The session-end wait should receive its event.");
    Require(ReferenceEquals(await monitor.WaitAsync(Kinds("session_end"), 0), sessionEnd),
        "The current session end should also be observable after publication.");
});

await Check("Zero and positive timeouts leave other waits and the current stop intact", async () =>
{
    var monitor = new DebugEventMonitor();
    var stop = new DebugStopEvent("breakpoint", "dbgEventReasonBreakpoint");
    monitor.Publish(stop);
    var pending = monitor.WaitAsync(Kinds("exception"), waitTimeoutMs);

    var zeroTimeout = monitor.WaitAsync(Kinds("exception"), 0);
    Require(zeroTimeout.IsCompleted, "An unmatched zero-timeout wait should complete synchronously.");
    Require(await zeroTimeout == null, "An unmatched zero-timeout wait should return null.");
    Require(await monitor.WaitAsync(Kinds("exception"), 25) == null, "An unmatched positive timeout should return null.");
    Require(!pending.IsCompleted, "One caller's timeout should not complete another caller's wait.");
    Require(monitor.IsCurrent(stop), "A timeout should not clear the current stop.");

    var exception = new DebugStopEvent("exception", "dbgEventReasonExceptionThrown");
    monitor.Publish(exception);
    Require(ReferenceEquals(await pending, exception), "The remaining wait should still receive a published event.");
});

await Check("Timeouts outside the allowed range are rejected even at a matching stop", async () =>
{
    var monitor = new DebugEventMonitor();
    monitor.Publish(new DebugStopEvent("breakpoint", "dbgEventReasonBreakpoint"));
    foreach (var timeoutMs in new[] { -1, 60001 })
    {
        try
        {
            await monitor.WaitAsync(Kinds("breakpoint"), timeoutMs);
        }
        catch (ArgumentOutOfRangeException ex) when (ex.ParamName == "timeoutMs")
        {
            continue;
        }

        throw new InvalidOperationException($"Timeout {timeoutMs} should be rejected.");
    }
});

await Check("An active hang is delivered to all matching waits and remains available to new callers", async () =>
{
    var monitor = new DebugEventMonitor();
    var hangOnly = monitor.WaitAsync(Kinds("hang_detected"), waitTimeoutMs);
    var either = monitor.WaitAsync(Kinds("hang_detected", "breakpoint"), waitTimeoutMs);
    var breakpointOnly = monitor.WaitAsync(Kinds("breakpoint"), waitTimeoutMs);
    var hang = new DebugStopEvent("hang_detected", "incident-1");
    monitor.SetHang(hang);

    var matched = await Task.WhenAll(hangOnly, either);
    Require(ReferenceEquals(matched[0], hang) && ReferenceEquals(matched[1], hang),
        "Both callers should receive the same incident.");
    Require(!breakpointOnly.IsCompleted, "A hang should leave a breakpoint-only wait pending.");
    var existingHang = monitor.WaitAsync(Kinds("hang_detected"), 0);
    Require(existingHang.IsCompleted && ReferenceEquals(await existingHang, hang),
        "A new caller should immediately receive the active incident.");

    var stop = new DebugStopEvent("breakpoint", "dbgEventReasonBreakpoint");
    monitor.Publish(stop);
    Require(ReferenceEquals(await breakpointOnly, stop), "The breakpoint waiter should receive its matching stop.");
    Require(ReferenceEquals(await monitor.WaitAsync(Kinds("hang_detected"), 0), hang),
        "Publishing a stop should preserve the independently tracked hang.");
    monitor.Resume();
    Require(ReferenceEquals(await monitor.WaitAsync(Kinds("hang_detected", "breakpoint"), 0), hang),
        "Clearing a stop should leave an active hang available.");
});

await Check("Closing a hang preserves the current stop and the next hang has its own incident ID", async () =>
{
    var monitor = new DebugEventMonitor();
    var first = new DebugStopEvent("hang_detected", "incident-1");
    var stop = new DebugStopEvent("breakpoint", "dbgEventReasonBreakpoint");
    monitor.SetHang(first);
    monitor.Publish(stop);
    monitor.SetHang(null);

    Require(await monitor.WaitAsync(Kinds("hang_detected"), 0) == null,
        "A closed incident should be absent from a new wait.");
    Require(monitor.IsCurrent(stop) && ReferenceEquals(await monitor.WaitAsync(Kinds("breakpoint"), 0), stop),
        "Closing the incident should preserve the stop.");
    var nextWait = monitor.WaitAsync(Kinds("hang_detected"), waitTimeoutMs);
    monitor.SetHang(null);
    Require(!nextWait.IsCompleted, "Repeatedly clearing a hang should leave the next wait pending.");

    var second = new DebugStopEvent("hang_detected", "incident-2");
    monitor.SetHang(second);
    var next = await nextWait;
    Require(ReferenceEquals(next, second) && next.Reason == "incident-2",
        "The wait should return the new incident ID.");
});

await Check("A hang event wait can time out while a longer wait receives the incident", async () =>
{
    var monitor = new DebugEventMonitor();
    var longer = monitor.WaitAsync(Kinds("hang_detected"), waitTimeoutMs);
    Require(await monitor.WaitAsync(Kinds("hang_detected"), 1) == null,
        "An unmatched wait at the smallest positive timeout should return null.");
    Require(!longer.IsCompleted, "The short timeout should leave the other wait pending.");

    var hang = new DebugStopEvent("hang_detected", "incident-1");
    monitor.SetHang(hang);
    Require(ReferenceEquals(await longer, hang), "The longer wait should still receive the incident.");
});

await CheckSync("A new window needs five seconds of observation and three seconds of continued timeouts",
    WindowHangDetectorTests.DetectionThresholds);
await CheckSync("A responsive sample resets the timeout streak before a hang",
    WindowHangDetectorTests.ResponseInterruptsStreak);
await CheckSync("A sampling gap over five seconds invalidates pending timeouts",
    WindowHangDetectorTests.SamplingGap);
await CheckSync("One hang emits one detection and one recovery, then can be detected again",
    WindowHangDetectorTests.DetectionAndRecoveryAreDistinct);
await CheckSync("Losing or replacing a window discards its detection and restarts the grace period",
    WindowHangDetectorTests.TargetChanges);
await CheckSync("A reset clears a pending streak and restarts the grace period for the same window",
    WindowHangDetectorTests.ResetRestartsObservation);
await CheckSync("Cause inference weighs a wait cycle ahead of CPU and preserves uncertainty",
    WindowHangDetectorTests.Inference);
await CheckSync("A blocked WPF dispatcher can still answer WM_NULL",
    WindowProbeTests.DispatcherWait);
await CheckSync("CPU samples require a matching window, elapsed time, and two measurements",
    WindowProbeTests.CpuSamples);

if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
{
    await CheckSync("WM_NULL detects a paused message pump and its recovery without displaying the window",
        WindowProbeTests.HiddenWindowResponses);
}

static HashSet<string> Kinds(params string[] names) => new HashSet<string>(names, StringComparer.Ordinal);

static Task CheckSync(string name, Action test) => Check(name, () =>
{
    test();
    return Task.CompletedTask;
});

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static async Task Check(string name, Func<Task> test)
{
    using (var deadline = new System.Threading.CancellationTokenSource())
    {
        var running = test();
        var timeout = Task.Delay(TimeSpan.FromSeconds(15), deadline.Token);
        if (await Task.WhenAny(running, timeout) != running)
            throw new TimeoutException(name);
        deadline.Cancel();
        await running;
    }

    Console.WriteLine("PASS " + name);
}

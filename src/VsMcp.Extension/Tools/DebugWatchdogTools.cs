using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;
using System.Threading;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE80;
using Newtonsoft.Json.Linq;
using VsMcp.Extension.McpServer;
using VsMcp.Extension.Services;
using VsMcp.Shared;
using VsMcp.Shared.Protocol;
using Task = System.Threading.Tasks.Task;

namespace VsMcp.Extension.Tools
{
    public static partial class DebuggerTools
    {
        // DTE events and tool handlers update this state only on the VS UI thread.
        private sealed class WatchSession
        {
            internal readonly string Id = Guid.NewGuid().ToString("N");
            internal readonly CancellationTokenSource Stop = new CancellationTokenSource();
            internal readonly Microsoft.VisualStudio.Threading.AsyncManualResetEvent Running =
                new Microsoft.VisualStudio.Threading.AsyncManualResetEvent(true);
            internal JObject ActiveIncident;
            internal string State = "waitingForWindow";
        }

        private static WatchSession _watch;
        private static long _watchEpoch;
        private static readonly List<JObject> Incidents = new List<JObject>();
        private static readonly Guid DefaultTransport = new Guid("708C1ECA-FF48-11D2-904F-00C04FA302A1");

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hwnd, StringBuilder name, int length);

        private static readonly object ProbeLock = new object();
        private static Task<bool> _pendingRead;
        private static string _pendingTarget;

        private static async Task<WindowProbe> SampleWindowAsync(int pid)
        {
            var sample = WindowProbe.Sample(pid);
            if (sample == null || !sample.Responded) return sample;
            var name = new StringBuilder(128);
            if (GetClassName(sample.Hwnd, name, name.Capacity) == 0 ||
                !name.ToString().StartsWith("HwndWrapper[", StringComparison.Ordinal)) return sample;

            // An STA can dispatch WM_NULL during a synchronous wait while WPF's dispatcher is blocked.
            Task<bool> read;
            lock (ProbeLock)
            {
                // A timeout cannot cancel an in-flight UIA provider call. Never queue another behind it.
                if (_pendingRead == null || _pendingRead.IsCompleted)
                {
                    _pendingTarget = sample.Identity;
                    _pendingRead = Task.Run(() =>
                    {
                        try
                        {
                            var root = AutomationElement.FromHandle(sample.Hwnd);
                            if (root.Current.ProcessId != sample.Pid) return false;
                            root.FindFirst(TreeScope.Children, Condition.TrueCondition);
                            return true;
                        }
                        catch (Exception) { return false; }
                    });
                }
                if (_pendingTarget != sample.Identity) return sample;
                read = _pendingRead;
            }
            await Task.WhenAny(read, Task.Delay(500)).ConfigureAwait(false);
            if (!read.IsCompleted) sample.AutomationResponded = false;
            else if (await read.ConfigureAwait(false)) sample.AutomationResponded = true;
            return sample;
        }

        private static void RegisterWatchdog(McpToolRegistry registry, VsServiceAccessor accessor)
        {
            registry.Register(new McpToolDefinition("debug_watchdog_start", "Monitor the local GUI debuggee in this session. debug_start enables this automatically.", SchemaBuilder.Empty()),
                async args =>
                {
                    var dte = await accessor.GetDteAsync();
                    return await accessor.RunOnUIThreadAsync(() =>
                    {
                        StartObserving(dte);
                        if (dte.Debugger.CurrentMode == dbgDebugMode.dbgDesignMode || _observationEvents == null)
                            return McpToolResult.Error("An active, observable debug session is required.");
                        StartWatchdog(accessor, dte);
                        return WatchStatus();
                    });
                });
            registry.Register(new McpToolDefinition("debug_watchdog_stop", "Disable monitoring for the current debug session. Incident history remains available.", SchemaBuilder.Empty()),
                args => accessor.RunOnUIThreadAsync(() =>
                {
                    StopWatchdog("monitorStopped");
                    return WatchStatus();
                }));
            registry.Register(new McpToolDefinition("debug_watchdog_status", "Read monitoring state and active incident ID.", SchemaBuilder.Empty()),
                args => accessor.RunOnUIThreadAsync(WatchStatus));
            registry.Register(new McpToolDefinition("debug_get_incidents", "List the latest 32 incidents across debug sessions in this VS instance, newest first.", SchemaBuilder.Empty()),
                args => accessor.RunOnUIThreadAsync(() => McpToolResult.Success(Incidents.AsEnumerable().Reverse().Select(i => new
                {
                    incidentId = (string)i["incidentId"], sessionId = (string)i["sessionId"], detectedAt = i["detectedAt"],
                    state = (string)i["state"], processId = i["facts"]?["processId"]
                }))));
            registry.Register(new McpToolDefinition("debug_get_incident", "Read saved observations and diagnosis by incident ID.",
                SchemaBuilder.Create().AddString("incidentId", "ID from hang_detected or debug_get_incidents", true).Build()),
                args => accessor.RunOnUIThreadAsync(() =>
                {
                    var item = Incidents.Find(i => (string)i["incidentId"] == (string)args["incidentId"]);
                    return item == null ? McpToolResult.Error("Unknown incidentId") : McpToolResult.Success(item);
                }));
            registry.Register(new McpToolDefinition("debug_diagnose_hang", "Inspect the current GUI window or read multiple thread stacks when already in break mode. Leaves debugger selection and execution unchanged.", SchemaBuilder.Empty()),
                args => DiagnoseHangAsync(accessor));
        }

        private static McpToolResult WatchStatus() => McpToolResult.Success(new
        {
            enabled = _watch != null, state = _watch?.State ?? "stopped", sessionId = _watch?.Id,
            incidentId = (string)_watch?.ActiveIncident?["incidentId"], incidentCount = Incidents.Count
        });

        private static void StartWatchdog(VsServiceAccessor accessor, DTE2 dte)
        {
            if (_watch != null || _observationEvents == null) return;
            var session = new WatchSession();
            _watch = session;
            if (dte.Debugger.CurrentMode == dbgDebugMode.dbgBreakMode) WatchdogModeChanged("break");
            _ = Task.Run(() => WatchLoopAsync(accessor, dte, session));
        }

        private static void CloseIncident(WatchSession session, string reason)
        {
            if (session.ActiveIncident == null) return;
            session.ActiveIncident["state"] = reason;
            session.ActiveIncident["closedAt"] = DateTime.UtcNow;
            session.ActiveIncident = null;
            Monitor.SetHang(null);
        }

        private static void WatchdogModeChanged(string state)
        {
            _watchEpoch++;
            if (_watch == null) return;
            CloseIncident(_watch, state);
            if (state == "break") _watch.Running.Reset();
            else _watch.Running.Set();
            _watch.State = state;
        }

        private static void StopWatchdog(string reason)
        {
            WatchdogModeChanged(reason);
            _watch?.Stop.Cancel();
            _watch = null;
        }

        internal static int WatchTarget(DTE2 dte)
        {
            if (dte.Debugger.CurrentMode != dbgDebugMode.dbgRunMode) return 0;
            var processes = dte.Debugger.DebuggedProcesses;
            if (processes.Count == 0) return 0;
            var process = (processes.Count == 1 ? processes.Item(1) : dte.Debugger.CurrentProcess) as Process2;
            if (process == null || !Guid.TryParse(process.Transport.ID, out var id) || id != DefaultTransport) return 0;
            var host = process.TransportQualifier;
            if (!string.IsNullOrEmpty(host) && !string.Equals(host, Environment.MachineName, StringComparison.OrdinalIgnoreCase)
                && !string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)) return 0;
            return process.ProcessID;
        }

        private static async Task WatchLoopAsync(VsServiceAccessor accessor, DTE2 dte, WatchSession session)
        {
            var token = session.Stop.Token;
            var detector = new WindowHangDetector();
            var clock = Stopwatch.StartNew();
            long epoch = -1;
            WindowProbe previous = null;
            string publishedState = null;
            try
            {
                while (!token.IsCancellationRequested)
                {
                    await Task.Delay(1500, token).ConfigureAwait(false);
                    await session.Running.WaitAsync().ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var target = await accessor.RunOnUIThreadAsync(() =>
                        {
                            if (_watch != session) return (epoch: _watchEpoch, pid: 0);
                            if (dte.Debugger.CurrentMode == dbgDebugMode.dbgDesignMode) StopWatchdog("sessionEnded");
                            return (epoch: _watchEpoch, pid: _watch == session ? WatchTarget(dte) : 0);
                        }).ConfigureAwait(false);
                        if (token.IsCancellationRequested) return;
                        if (epoch != target.epoch)
                        {
                            detector.Reset();
                            previous = null;
                            publishedState = null;
                            epoch = target.epoch;
                        }
                        var sample = target.pid > 0
                            ? await Task.Run(() => SampleWindowAsync(target.pid), token).ConfigureAwait(false) : null;
                        var cpu = sample?.CpuSince(previous);
                        bool changed = previous?.Identity != sample?.Identity;
                        previous = sample;
                        var transition = detector.Observe(sample?.Identity, clock.ElapsedMilliseconds, sample?.Responsive ?? false);
                        var state = sample == null ? "waitingForWindow" : detector.IsHanging ? "hangDetected" : "monitoring";
                        // A healthy sample needs no second round trip to the VS dispatcher.
                        if (!changed && publishedState == state && transition == HangTransition.None) continue;
                        var incident = await accessor.RunOnUIThreadAsync(() =>
                        {
                            if (_watch != session || target.epoch != _watchEpoch) return null;
                            if (session.State == "break") return null;
                            if (sample != null && WatchTarget(dte) != target.pid)
                            {
                                WatchdogModeChanged("targetChanged");
                                return null;
                            }
                            if (changed) CloseIncident(session, "targetChanged");
                            publishedState = session.State = state;
                            if (transition == HangTransition.Recovered) CloseIncident(session, "recovered");
                            if (transition != HangTransition.Detected) return null;
                            var facts = sample.ProbeFacts(cpu);
                            facts["consecutiveTimeouts"] = detector.TimeoutSamples;
                            facts["timeoutSpanMs"] = detector.TimeoutSpanMs;
                            ReadDebugOutput(dte, facts);
                            var item = new JObject
                            {
                                ["incidentId"] = Guid.NewGuid().ToString("N"), ["sessionId"] = session.Id,
                                ["detectedAt"] = DateTime.UtcNow, ["state"] = "active", ["facts"] = facts,
                                ["inference"] = WindowHangDetector.Interpret(null, cpu), ["collectingEvidence"] = true
                            };
                            if (Incidents.Count >= 32) Incidents.RemoveAt(0);
                            Incidents.Add(item);
                            session.ActiveIncident = item;
                            Monitor.SetHang(new DebugStopEvent("hang_detected", (string)item["incidentId"]));
                            return item;
                        }).ConfigureAwait(false);
                        if (incident != null)
                        {
                            var evidence = await Task.Run(() => sample.Evidence(cpu)).ConfigureAwait(false);
                            await accessor.RunOnUIThreadAsync(() =>
                            {
                                ((JObject)incident["facts"]).Merge(evidence);
                                incident["inference"] = WindowHangDetector.Interpret((bool?)evidence["waitChain"]?["cycle"], cpu);
                                incident["collectingEvidence"] = false;
                            }).ConfigureAwait(false);
                        }
                    }
                    catch (Exception ex) when (!token.IsCancellationRequested)
                    {
                        Debug.WriteLine(ex);
                        try
                        {
                            await accessor.RunOnUIThreadAsync(() =>
                            {
                                if (_watch == session) WatchdogModeChanged("observationUnavailable");
                            }).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) { }
                    }
                }
            }
            catch (Exception) when (token.IsCancellationRequested) { }
            finally { session.Stop.Dispose(); }
        }

        private static async Task<McpToolResult> DiagnoseHangAsync(VsServiceAccessor accessor)
        {
            var dte = await accessor.GetDteAsync();
            var data = new JObject();
            var target = await accessor.RunOnUIThreadAsync(() =>
            {
                var mode = dte.Debugger.CurrentMode;
                data["mode"] = mode.ToString();
                if (_watch?.ActiveIncident != null) data["incidentId"] = (string)_watch.ActiveIncident["incidentId"];
                ReadDebugOutput(dte, data);
                if (mode == dbgDebugMode.dbgBreakMode)
                {
                    Read(data, "threads", () =>
                    {
                        var stacks = new JArray();
                        foreach (EnvDTE.Thread thread in ((Process2)dte.Debugger.CurrentProcess).Threads)
                        {
                            var entry = new JObject();
                            Read(entry, "id", () => thread.ID);
                            Read(entry, "stack", () => Stack(thread));
                            stacks.Add(entry);
                            if (stacks.Count >= 16) break;
                        }
                        return stacks;
                    });
                }
                return (pid: WatchTarget(dte), epoch: _watchEpoch);
            }).ConfigureAwait(false);
            if (target.pid <= 0)
            {
                if (data["threads"]?.Type == JTokenType.Null) data["unavailable"] = "Thread stacks are unavailable for this debug engine.";
                else if (data["threads"] == null) data["unavailable"] = "No unambiguous running local GUI target.";
                return McpToolResult.Success(data);
            }
            try
            {
                var sample = await Task.Run(() => SampleWindowAsync(target.pid)).ConfigureAwait(false);
                if (sample == null) data["unavailable"] = "No observable main window.";
                else
                {
                    var facts = await Task.Run(() => sample.Evidence(null)).ConfigureAwait(false);
                    if (await accessor.RunOnUIThreadAsync(() => _watchEpoch == target.epoch && WatchTarget(dte) == target.pid))
                    {
                        data["facts"] = facts;
                        if (!sample.Responsive) data["inference"] = WindowHangDetector.Interpret((bool?)facts["waitChain"]?["cycle"], null);
                    }
                    else data["unavailable"] = "Debugger state changed during sampling.";
                }
            }
            catch (Exception ex) { data["unavailable"] = ex.Message; }
            return McpToolResult.Success(data);
        }
    }
}

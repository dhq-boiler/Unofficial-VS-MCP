using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using EnvDTE;
using EnvDTE80;
using Newtonsoft.Json.Linq;
using VsMcp.Extension.McpServer;
using VsMcp.Extension.Services;
using VsMcp.Shared;
using VsMcp.Shared.Protocol;

namespace VsMcp.Extension.Tools
{
    public static partial class DebuggerTools
    {
        // Win32 imports for the debug_start visible-window anchor (Phase 2).
        private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);

        private const uint GW_OWNER = 4;

        public static void Register(McpToolRegistry registry, VsServiceAccessor accessor)
        {
            RegisterDebugEvents(registry, accessor);
            RegisterWatchdog(registry, accessor);
            registry.Register(
                new McpToolDefinition(
                    "debug_start",
                    "F5: start the startup project WITH the debugger attached (breakpoints hit, exceptions break into VS). Use this when the user wants to debug. For run-without-debugging (Ctrl+F5), use debug_start_without_debugging. Visual Studio or the debuggee may activate on launch or break.",
                    SchemaBuilder.Empty()),
                args => DebugStartAsync(accessor));

            registry.Register(
                new McpToolDefinition(
                    "debug_start_without_debugging",
                    "Ctrl+F5: run the startup project WITHOUT the debugger attached (breakpoints are ignored, exceptions do not break into VS). Use this when the user wants to just run the app. For debugging (F5) with breakpoints, use debug_start. Visual Studio or the debuggee may activate on launch or break.",
                    SchemaBuilder.Empty()),
                args => DebugStartWithoutDebuggingAsync(accessor));

            registry.Register(
                new McpToolDefinition(
                    "debug_stop",
                    "Stop the current debug session normally (Shift+F5). Detaches and terminates the debuggee like clicking the VS Stop button. This is the default 'stop debugging' action. To detach without terminating, use process_detach. To force-kill a specific debugged process, use process_terminate.",
                    SchemaBuilder.Empty()),
                args => DebugStopAsync(accessor));

            registry.Register(
                new McpToolDefinition(
                    "debug_restart",
                    "Restart debugging the current session. Visual Studio or the debuggee may activate on launch or break.",
                    SchemaBuilder.Empty()),
                args => DebugRestartAsync(accessor));

            registry.Register(
                new McpToolDefinition(
                    "debug_attach",
                    "Attach the debugger to a running process by name or PID. Visual Studio or the debuggee may activate on launch or break.",
                    SchemaBuilder.Create()
                        .AddString("processName", "Name of the process to attach to (e.g. 'myapp')")
                        .AddInteger("processId", "PID of the process to attach to")
                        .Build()),
                args => DebugAttachAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "debug_break",
                    "Break (pause) the debugger at the current execution point. Visual Studio or the debuggee may activate on launch or break.",
                    SchemaBuilder.Empty()),
                args => DebugBreakAsync(accessor));

            registry.Register(
                new McpToolDefinition(
                    "debug_continue",
                    "Continue (resume) execution after a breakpoint or break. Visual Studio or the debuggee may activate on launch or break.",
                    SchemaBuilder.Empty()),
                args => DebugContinueAsync(accessor));

            registry.Register(
                new McpToolDefinition(
                    "debug_step",
                    "Step through code. direction: over (F10), into (F11), or out (Shift+F11). Visual Studio or the debuggee may activate on launch or break.",
                    SchemaBuilder.Create()
                        .AddEnum("direction", "Step direction", new[] { "over", "into", "out" }, required: true)
                        .Build()),
                args => DebugStepAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "debug_get_callstack",
                    "Get the current call stack of the active thread",
                    SchemaBuilder.Empty()),
                args => DebugGetCallstackAsync(accessor));

            registry.Register(
                new McpToolDefinition(
                    "debug_get_locals",
                    "Read locals without changing the selected thread or frame. If needed, return a managed frame with locals and its location",
                    SchemaBuilder.Empty()),
                args => DebugGetLocalsAsync(accessor));

            registry.Register(
                new McpToolDefinition(
                    "debug_get_threads",
                    "Get all threads in the current debug session",
                    SchemaBuilder.Empty()),
                args => DebugGetThreadsAsync(accessor));

            registry.Register(
                new McpToolDefinition(
                    "debug_get_mode",
                    "Get the current debugger mode (Design, Running, or Break)",
                    SchemaBuilder.Empty()),
                args => DebugGetModeAsync(accessor));

            registry.Register(
                new McpToolDefinition(
                    "debug_evaluate",
                    "Evaluate an expression in the selected debug frame. Use inspection expressions only; property and method evaluation can execute debuggee code. Must be in break mode. Use this to inspect variable values. For expressions WITH side effects (assignments, mutating method calls) use immediate_execute. To persist an expression that re-evaluates across breaks, use watch_add.",
                    SchemaBuilder.Create()
                        .AddString("expression", "The expression to evaluate", required: true)
                        .Build()),
                args => DebugEvaluateAsync(accessor, args));
        }

        private static HashSet<uint> GetDebuggedProcessIds(DTE2 dte)
        {
            var set = new HashSet<uint>();
            try
            {
                foreach (EnvDTE.Process p in dte.Debugger.DebuggedProcesses)
                {
                    try { set.Add((uint)p.ProcessID); } catch { }
                }
            }
            catch { }
            return set;
        }

        private static bool AllExited(HashSet<uint> pids)
        {
            if (pids == null || pids.Count == 0) return false;
            foreach (var pid in pids)
            {
                try
                {
                    using (var p = System.Diagnostics.Process.GetProcessById((int)pid))
                    {
                        if (!p.HasExited) return false;
                    }
                }
                catch
                {
                    // Process not found — treat as exited.
                }
            }
            return true;
        }

        private static bool AnyVisibleTopLevelWindow(HashSet<uint> pids)
        {
            if (pids == null || pids.Count == 0) return false;
            var found = false;
            EnumWindows((hwnd, _) =>
            {
                try
                {
                    GetWindowThreadProcessId(hwnd, out uint pid);
                    if (pids.Contains(pid) && IsWindowVisible(hwnd) && GetWindow(hwnd, GW_OWNER) == IntPtr.Zero)
                    {
                        found = true;
                        return false; // stop enum
                    }
                }
                catch { }
                return true;
            }, IntPtr.Zero);
            return found;
        }

        private static void RunDebugCommand(Action command)
        {
            FocusGuard.RunDebugCommand(command, _observationEvents != null);
        }

        private static async Task<bool> StartDebuggerAsync(VsServiceAccessor accessor, DTE2 dte)
        {
            var run = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void NotifyStart(TaskCompletionSource<bool> signal)
            {
                if (!run.Task.IsCompleted && !stopped.Task.IsCompleted) StartWatchdog(accessor, dte);
                signal.TrySetResult(true);
            }
            _dispDebuggerEvents_OnEnterRunModeEventHandler onRun = reason => NotifyStart(run);
            _dispDebuggerEvents_OnEnterBreakModeEventHandler onBreak =
                (dbgEventReason reason, ref dbgExecutionAction action) => NotifyStart(stopped);
            // A short-lived program can finish before its first window appears.
            _dispDebuggerEvents_OnEnterDesignModeEventHandler onEnd = reason => stopped.TrySetResult(run.Task.IsCompleted);
            DebuggerEvents events = null;
            try
            {
                await accessor.RunOnUIThreadAsync(() =>
                {
                    StartObserving(dte);
                    events = dte.Events.DebuggerEvents;
                    events.OnEnterRunMode += onRun;
                    events.OnEnterBreakMode += onBreak;
                    events.OnEnterDesignMode += onEnd;
                    RunDebugCommand(() => dte.Solution.SolutionBuild.Debug());
                });
                await Task.WhenAny(run.Task, stopped.Task, Task.Delay(TimeSpan.FromSeconds(10)));
                if (stopped.Task.IsCompleted) return await stopped.Task;
                if (!run.Task.IsCompleted)
                    return await accessor.RunOnUIThreadAsync(() =>
                    {
                        if (dte.Debugger.CurrentMode == dbgDebugMode.dbgDesignMode) return false;
                        if (!run.Task.IsCompleted && !stopped.Task.IsCompleted) StartWatchdog(accessor, dte);
                        return true;
                    });

                var pids = await accessor.RunOnUIThreadAsync(() => GetDebuggedProcessIds(dte));
                return await WaitForDebuggeeWindowAsync(pids, stopped);
            }
            finally
            {
                await accessor.RunOnUIThreadAsync(() =>
                {
                    if (events == null) return;
                    try { events.OnEnterRunMode -= onRun; } catch (COMException) { }
                    try { events.OnEnterBreakMode -= onBreak; } catch (COMException) { }
                    try { events.OnEnterDesignMode -= onEnd; } catch (COMException) { }
                    if (dte.Debugger.CurrentMode == dbgDebugMode.dbgDesignMode) FocusGuard.Release();
                });
            }
        }

        private static async Task<bool> WaitForDebuggeeWindowAsync(HashSet<uint> pids, TaskCompletionSource<bool> stopped)
        {
            var elapsed = System.Diagnostics.Stopwatch.StartNew();
            while (!stopped.Task.IsCompleted && elapsed.Elapsed < TimeSpan.FromSeconds(20))
            {
                if (AllExited(pids)) return true;
                if (AnyVisibleTopLevelWindow(pids)) break;
                await Task.WhenAny(stopped.Task, Task.Delay(200));
            }
            return !stopped.Task.IsCompleted || await stopped.Task;
        }

        private static async Task<McpToolResult> DebugStartAsync(VsServiceAccessor accessor)
        {
            var dte = await accessor.GetDteAsync();
            return await StartDebuggerAsync(accessor, dte)
                ? McpToolResult.Success("Debugging started")
                : McpToolResult.Error("The debugger did not enter running or break mode.");
        }

        private static async Task<McpToolResult> DebugStartWithoutDebuggingAsync(VsServiceAccessor accessor)
        {
            var dte = await accessor.GetDteAsync();
            await accessor.RunOnUIThreadAsync(() => dte.ExecuteCommand("Debug.StartWithoutDebugging"));
            return McpToolResult.Success("Started without debugging");
        }

        private static async Task<McpToolResult> DebugStopAsync(VsServiceAccessor accessor)
        {
            var dte = await accessor.GetDteAsync();
            var stopped = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _dispDebuggerEvents_OnEnterDesignModeEventHandler onEnd = reason => stopped.TrySetResult(true);
            DebuggerEvents events = null;
            try
            {
                var dispatched = await accessor.RunOnUIThreadAsync(() =>
                {
                    if (dte.Debugger.CurrentMode == dbgDebugMode.dbgDesignMode) return false;
                    events = dte.Events.DebuggerEvents;
                    events.OnEnterDesignMode += onEnd;
                    RunDebugCommand(() => dte.Debugger.Stop(false));
                    return true;
                });
                if (!dispatched) return McpToolResult.Error("Debugger is not running");
                await Task.WhenAny(stopped.Task, Task.Delay(TimeSpan.FromSeconds(15)));
                return await accessor.RunOnUIThreadAsync(() => dte.Debugger.CurrentMode == dbgDebugMode.dbgDesignMode)
                    ? McpToolResult.Success("Debugging stopped")
                    : McpToolResult.Error("Debugger has not stopped.");
            }
            finally
            {
                if (events != null)
                    await accessor.RunOnUIThreadAsync(() => { events.OnEnterDesignMode -= onEnd; });
            }
        }

        private static async Task<McpToolResult> DebugRestartAsync(VsServiceAccessor accessor)
        {
            var stop = await DebugStopAsync(accessor);
            if (stop.IsError) return stop;
            return await DebugStartAsync(accessor);
        }

        private static async Task<McpToolResult> DebugAttachAsync(VsServiceAccessor accessor, JObject args)
        {
            var processName = args.Value<string>("processName");
            var processId = args.Value<int?>("processId");

            if (string.IsNullOrEmpty(processName) && !processId.HasValue)
                return McpToolResult.Error("Either 'processName' or 'processId' is required");

            return await accessor.RunOnUIThreadAsync(() =>
            {
                var dte = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory
                    .Run(() => accessor.GetDteAsync());

                var processes = dte.Debugger.LocalProcesses;
                foreach (Process2 process in processes)
                {
                    try
                    {
                        bool match = false;
                        if (processId.HasValue && process.ProcessID == processId.Value)
                            match = true;
                        else if (!string.IsNullOrEmpty(processName) &&
                                 process.Name.IndexOf(processName, StringComparison.OrdinalIgnoreCase) >= 0)
                            match = true;

                        if (match)
                        {
                            RunDebugCommand(() => process.Attach());
                            return McpToolResult.Success(new
                            {
                                message = $"Attached to process: {process.Name} (PID: {process.ProcessID})",
                                processName = process.Name,
                                processId = process.ProcessID
                            });
                        }
                    }
                    catch { }
                }

                return McpToolResult.Error($"Process not found: {processName ?? processId?.ToString()}");
            });
        }

        private static async Task<McpToolResult> DebugBreakAsync(VsServiceAccessor accessor)
        {
            return await accessor.RunOnUIThreadAsync(() =>
            {
                var dte = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory
                    .Run(() => accessor.GetDteAsync());

                if (dte.Debugger.CurrentMode != dbgDebugMode.dbgRunMode)
                    return McpToolResult.Error("Debugger must be in Running mode to break");

                RunDebugCommand(() => dte.Debugger.Break(false));
                return McpToolResult.Success("Debugger paused");
            });
        }

        private static async Task<McpToolResult> DebugContinueAsync(VsServiceAccessor accessor)
        {
            return await accessor.RunOnUIThreadAsync(() =>
            {
                var dte = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory
                    .Run(() => accessor.GetDteAsync());

                if (dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode)
                    return McpToolResult.Error("Debugger must be in Break mode to continue");

                RunDebugCommand(() => dte.Debugger.Go(false));
                return McpToolResult.Success("Execution continued");
            });
        }

        private static async Task<McpToolResult> DebugStepAsync(VsServiceAccessor accessor, JObject args)
        {
            var direction = args.Value<string>("direction");
            if (string.IsNullOrEmpty(direction))
                return McpToolResult.Error("Parameter 'direction' is required");

            return await accessor.RunOnUIThreadAsync(() =>
            {
                var dte = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory
                    .Run(() => accessor.GetDteAsync());

                if (dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode)
                    return McpToolResult.Error("Debugger must be in Break mode to step");

                switch (direction)
                {
                    case "over":
                        RunDebugCommand(() => dte.Debugger.StepOver(false));
                        return McpToolResult.Success("Stepped over");
                    case "into":
                        RunDebugCommand(() => dte.Debugger.StepInto(false));
                        return McpToolResult.Success("Stepped into");
                    case "out":
                        RunDebugCommand(() => dte.Debugger.StepOut(false));
                        return McpToolResult.Success("Stepped out");
                    default:
                        return McpToolResult.Error($"Unknown direction: '{direction}'. Use 'over', 'into', or 'out'.");
                }
            });
        }

        private static async Task<McpToolResult> DebugGetCallstackAsync(VsServiceAccessor accessor)
        {
            return await accessor.RunOnUIThreadAsync(() =>
            {
                var dte = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory
                    .Run(() => accessor.GetDteAsync());

                if (dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode)
                    return McpToolResult.Error("Debugger must be in Break mode to get callstack");

                var thread = dte.Debugger.CurrentThread;
                var frames = new List<object>();

                foreach (StackFrame frame in thread.StackFrames)
                {
                    try
                    {
                        frames.Add(new
                        {
                            functionName = frame.FunctionName,
                            module = frame.Module,
                            fileName = DebugHelpers.TryGetFrameFileName(frame),
                            line = DebugHelpers.TryGetFrameLine(frame),
                            language = frame.Language
                        });
                    }
                    catch { }
                }

                return McpToolResult.Success(new
                {
                    threadId = thread.ID,
                    threadName = thread.Name,
                    frameCount = frames.Count,
                    frames
                });
            });
        }


        private static async Task<McpToolResult> DebugGetLocalsAsync(VsServiceAccessor accessor)
        {
            return await accessor.RunOnUIThreadAsync(() =>
            {
                var dte = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory
                    .Run(() => accessor.GetDteAsync());

                if (dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode)
                    return McpToolResult.Error("Debugger must be in Break mode to get locals");

                var frame = DebugHelpers.FindFrameWithLocals(dte.Debugger, out var threadId);
                if (frame?.Locals == null)
                    return McpToolResult.Error("No frame with accessible locals was found.");
                var locals = new List<object>();
                var frameInfo = new { threadId, functionName = frame.FunctionName, language = frame.Language,
                    file = DebugHelpers.TryGetFrameFileName(frame), line = DebugHelpers.TryGetFrameLine(frame) };

                foreach (Expression local in frame.Locals)
                {
                    try
                    {
                        var item = new Dictionary<string, object>
                        {
                            ["name"] = local.Name,
                            ["type"] = local.Type,
                            ["value"] = local.Value
                        };

                        // Include child members for complex types (up to 10)
                        if (local.DataMembers != null && local.DataMembers.Count > 0)
                        {
                            var members = new List<object>();
                            var count = 0;
                            foreach (Expression member in local.DataMembers)
                            {
                                if (count++ >= 10) break;
                                try
                                {
                                    members.Add(new
                                    {
                                        name = member.Name,
                                        type = member.Type,
                                        value = member.Value
                                    });
                                }
                                catch { }
                            }
                            item["members"] = members;
                        }

                        locals.Add(item);
                    }
                    catch { }
                }

                return McpToolResult.Success(new { frame = frameInfo, locals });
            });
        }

        private static async Task<McpToolResult> DebugGetThreadsAsync(VsServiceAccessor accessor)
        {
            return await accessor.RunOnUIThreadAsync(() =>
            {
                var dte = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory
                    .Run(() => accessor.GetDteAsync());

                if (dte.Debugger.CurrentMode == dbgDebugMode.dbgDesignMode)
                    return McpToolResult.Error("Debugger is not running");

                var threads = new List<object>();
                foreach (Thread thread in dte.Debugger.CurrentProgram.Threads)
                {
                    try
                    {
                        threads.Add(new
                        {
                            id = thread.ID,
                            name = thread.Name,
                            isFrozen = thread.IsFrozen,
                            isAlive = thread.IsAlive,
                            location = DebugHelpers.TryGetThreadLocation(thread)
                        });
                    }
                    catch { }
                }

                return McpToolResult.Success(new
                {
                    currentThreadId = dte.Debugger.CurrentThread?.ID,
                    threads
                });
            });
        }

        private static async Task<McpToolResult> DebugGetModeAsync(VsServiceAccessor accessor)
        {
            return await accessor.RunOnUIThreadAsync(() =>
            {
                var dte = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory
                    .Run(() => accessor.GetDteAsync());

                string mode;
                switch (dte.Debugger.CurrentMode)
                {
                    case dbgDebugMode.dbgRunMode:
                        mode = "Running";
                        break;
                    case dbgDebugMode.dbgBreakMode:
                        mode = "Break";
                        break;
                    case dbgDebugMode.dbgDesignMode:
                    default:
                        mode = "Design";
                        break;
                }

                return McpToolResult.Success(new { mode });
            });
        }

        private static async Task<McpToolResult> DebugEvaluateAsync(VsServiceAccessor accessor, JObject args)
        {
            var expression = args.Value<string>("expression");
            if (string.IsNullOrEmpty(expression))
                return McpToolResult.Error("Parameter 'expression' is required");

            return await accessor.RunOnUIThreadAsync(() =>
            {
                var dte = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory
                    .Run(() => accessor.GetDteAsync());

                if (dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode)
                    return McpToolResult.Error("Debugger must be in Break mode to evaluate expressions");

                var evalResult = DebugHelpers.TryEvaluateExpression(dte.Debugger, expression);
                if (evalResult == null)
                    return McpToolResult.Error("Expression evaluation failed: expression is unavailable in the selected frame");

                var resultText = $"[debug_evaluate] {expression} = {evalResult.Value}  ({evalResult.Type})";
                try
                {
                    OutputTools.WriteLine(dte, "VsMcp", resultText);
                }
                catch { /* best-effort */ }

                return McpToolResult.Success(new
                {
                    expression,
                    value = evalResult.Value,
                    type = evalResult.Type,
                    name = evalResult.Name,
                    frame = dte.Debugger.CurrentStackFrame?.FunctionName
                });
            });
        }
    }
}

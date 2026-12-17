using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Newtonsoft.Json.Linq;
using VsMcp.Extension.McpServer;
using VsMcp.Extension.Services;
using VsMcp.Shared;
using VsMcp.Shared.Protocol;
using static VsMcp.Extension.Tools.NativeMethods;

namespace VsMcp.Extension.Tools;

public static partial class UiTools
{
    private sealed class ComputerSession
    {
        internal readonly string Id = Guid.NewGuid().ToString("N");
        internal readonly ComputerConsent Consent = new ComputerConsent();
        internal string Mode;
        internal int Pid;
        internal long Started;
        internal IntPtr Window;
        internal Dictionary<string, JObject> Baseline;
        internal bool Partial;
        internal readonly Stopwatch CaptureClock = new Stopwatch();
        internal bool Current()
        {
            if (_computer != this || GetWindowThreadProcessId(Window, out var owner) == 0 || owner != Pid) return false;
            using (var p = Process.GetProcessById(Pid))
                return p.StartTime.ToUniversalTime().Ticks == Started && p.MainWindowHandle == Window;
        }
    }

    private static volatile ComputerSession _computer;
    private static readonly SemaphoreSlim ComputerGate = new SemaphoreSlim(1, 1);

    [DllImport("user32.dll")]
    private static extern IntPtr GetThreadDesktop(uint id);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder buffer, int length, out int needed);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    internal static string CurrentDesktop() => ThreadDesktopName(GetCurrentThreadId());

    private static string DesktopOf(IntPtr window) => ThreadDesktopName(GetWindowThreadProcessId(window, out _));

    private static string ThreadDesktopName(uint id)
    {
        var buffer = new StringBuilder(256);
        return id != 0 && GetUserObjectInformation(GetThreadDesktop(id), 2, buffer, buffer.Capacity * 2, out _)
            ? buffer.ToString() : null;
    }

    internal static void EndComputerSession()
    {
        var prior = _computer;
        _computer = null;
        prior?.Consent.Close();
    }

    private static void RegisterComputer(McpToolRegistry registry, VsServiceAccessor accessor)
    {
        SchemaBuilder Session() => SchemaBuilder.Create().AddString("sessionId", "ID returned by computer_open", true);
        void Add(string tool, string description, SchemaBuilder schema) =>
            registry.Register(new McpToolDefinition(tool, description, schema.Build()),
                args => ComputerAsync(accessor, tool, args));

        Add("computer_open", "Pin the current running local debuggee main window. Background by default. Isolated requires the separate VsMcp desktop launcher. Interactive requires user approval for each physical action.",
            SchemaBuilder.Create().AddEnum("mode", "Execution mode", new[] { "background", "isolated", "interactive" }));
        Add("computer_status", "Check the pinned window, foreground and physical approval state.", Session());
        Add("computer_close", "Release the pinned session and cancel permission. Does not stop debugging.", Session());
        Add("computer_observe", "Read up to 150 UIA nodes and set the baseline for diff/wait. Optional image falls back to a labeled UIA layout when capture is blank.",
            Session().AddBoolean("screenshot", "Include a target-window image. May contain sensitive content."));
        Add("computer_diff", "Return semantic changes since the last observe without replacing the baseline.", Session());
        Add("computer_wait", "Wait for changes since observe, or for a specific AutomationId to appear or disappear.",
            Session().AddString("automationId", "Optional exact AutomationId").AddBoolean("absent", "Wait for disappearance")
                .AddInteger("timeoutMs", "0 to 30000, default 5000"));
        Add("computer_act", "Run one UIA operation by unique automationId. Physical pointer or key actions require interactive mode and explicit one-time VS approval. Never retry an uncertain action.",
            Session().AddEnum("action", "Operation", new[] { "click", "setValue", "toggle", "select", "scroll", "pointerClick", "rightClick", "doubleClick", "drag", "key" }, true)
                .AddString("automationId", "Exact ID for UIA operations").AddString("text", "Complete replacement value")
                .AddInteger("clicks", "Scroll steps, -10 to 10 except zero; negative is down").AddBoolean("horizontal", "Horizontal scroll")
                .AddInteger("x", "Physical screen X").AddInteger("y", "Physical screen Y")
                .AddInteger("endX", "Drag end screen X").AddInteger("endY", "Drag end screen Y")
                .AddEnum("key", "One navigation key", NavigationKeys));
    }

    private static readonly string[] NavigationKeys = { "enter", "tab", "escape", "up", "down", "left", "right", "space" };

    private static async Task<McpToolResult> ComputerAsync(VsServiceAccessor accessor, string tool, JObject args)
    {
        if (!await ComputerGate.WaitAsync(0)) return McpToolResult.Error("Computer operation in progress.");
        try
        {
            var s = _computer;
            if (tool != "computer_open" && (s == null || s.Id != (string)args["sessionId"]))
                return McpToolResult.Error("Unknown or expired session. Open the target again.");
            if (tool == "computer_close")
                return await accessor.RunOnUIThreadAsync(() => { EndComputerSession(); return McpToolResult.Success(new { closed = true }); });
            var dte = await accessor.GetDteAsync();
            var target = await accessor.RunOnUIThreadAsync(() =>
            {
                var t = ResolveDebuggeeWindow(accessor);
                return t.hwnd != IntPtr.Zero && DebuggerTools.WatchTarget(dte) == t.pid ? t : (pid: 0, hwnd: IntPtr.Zero);
            });
            if (tool == "computer_open")
            {
                if (s != null) return McpToolResult.Error("A session is already open. Close it before changing targets.");
                if (target.pid == 0) return McpToolResult.Error("A running local debuggee with a main window is required.");
                var mode = (string)args["mode"] ?? "background";
                var desktop = DesktopOf(target.hwnd);
                using (var vs = Process.GetCurrentProcess())
                using (var p = Process.GetProcessById(target.pid))
                {
                    if (!ComputerPolicy.CanOpen(mode, desktop) || desktop != DesktopOf(vs.MainWindowHandle))
                        return McpToolResult.Error("Desktop mismatch. Use background mode or start VS on the isolated desktop.");
                    s = new ComputerSession { Pid = target.pid, Window = target.hwnd, Mode = mode, Started = p.StartTime.ToUniversalTime().Ticks };
                    _computer = s;
                }
            }
            if (s.Pid != target.pid || s.Window != target.hwnd || !s.Current())
            {
                await accessor.RunOnUIThreadAsync(() => { EndComputerSession(); return true; });
                return McpToolResult.Error("Target changed. Session closed.");
            }
            if (tool == "computer_open" || tool == "computer_status")
                return await accessor.RunOnUIThreadAsync(() => McpToolResult.Success(new
                {
                    sessionId = s.Id, mode = s.Mode, processId = s.Pid, window = s.Window.ToInt64(),
                    foreground = GetForegroundWindow() == s.Window, approval = s.Consent.State,
                    isolated = ComputerPolicy.IsIsolated(DesktopOf(s.Window)), hasBaseline = s.Baseline != null
                }));
            if (tool == "computer_act") return await ComputerActAsync(accessor, s, args);
            return await InspectComputerAsync(s, tool, args);
        }
        catch (InputStopped ex) { return McpToolResult.Error(ex.Message); }
        catch (Exception)
        {
            return McpToolResult.Error("Could not confirm the operation. Check computer_status, debug_get_incidents and observe before retrying.");
        }
        finally { ComputerGate.Release(); }
    }

    private sealed class ComputerView
    {
        internal readonly Dictionary<string, JObject> Nodes = new Dictionary<string, JObject>();
        internal bool Truncated;
    }

    private static ComputerView ReadView(ComputerSession s)
    {
        var view = new ComputerView();
        var walker = TreeWalker.ControlViewWalker;
        void Visit(AutomationElement element, int depth)
        {
            if (element.Current.ProcessId != s.Pid) return;
            if (depth > 16 || view.Nodes.Count >= 150) { view.Truncated = true; return; }
            var key = string.Join(".", element.GetRuntimeId());
            var node = JObject.FromObject(BuildElementInfo(element));
            if (element.Current.IsPassword) node["name"] = null;
            node["focused"] = element.Current.HasKeyboardFocus;
            node["id"] = key;
            if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle))
                node["toggle"] = ((TogglePattern)toggle).Current.ToggleState.ToString();
            if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var selection))
                node["selected"] = ((SelectionItemPattern)selection).Current.IsSelected;
            view.Nodes.Add(key, node);
            for (var child = walker.GetFirstChild(element); child != null; child = walker.GetNextSibling(child))
            {
                Visit(child, depth + 1);
                if (view.Truncated) return;
            }
        }
        Visit(AutomationElement.FromHandle(s.Window), 0);
        return view;
    }

    private static readonly SemaphoreSlim ViewGate = new SemaphoreSlim(1, 1);

    private static async Task<McpToolResult> InspectComputerAsync(ComputerSession s, string tool, JObject args)
    {
        var observe = tool == "computer_observe";
        var wait = tool == "computer_wait";
        var id = wait ? (string)args["automationId"] : null;
        var absent = args.Value<bool?>("absent") == true;
        var timeout = args.Value<int?>("timeoutMs") ?? 5000;
        if (timeout < 0 || timeout > 30000 || (absent && string.IsNullOrEmpty(id)))
            return McpToolResult.Error("Use 0..30000 ms and supply automationId for absent.");
        if (!observe && id == null && s.Baseline == null)
            return McpToolResult.Error("Call computer_observe first.");
        var clock = Stopwatch.StartNew();
        var timedOut = McpToolResult.Success(new { timedOut = true, timeoutMs = timeout });
        do
        {
            if (!s.Current()) return McpToolResult.Error("Pinned window unavailable.");
            if (!await ViewGate.WaitAsync(0)) return McpToolResult.Error("An earlier UIA read is still in progress.");
            var read = RunOnBackgroundSTAAsync(() =>
            {
                try { return WithDpiAwareness(() => ReadView(s)); }
                finally { ViewGate.Release(); }
            });
            int budget = wait && timeout > 0 ? Math.Max(1, timeout - (int)clock.ElapsedMilliseconds) : 5000;
            if (await Task.WhenAny(read, Task.Delay(budget)) != read)
                return wait ? timedOut : McpToolResult.Error("UIA read timed out. Check debug_get_incidents.");
            var view = await read;
            if (!s.Current()) return McpToolResult.Error("Target changed during observation.");
            if (observe)
            {
                s.Baseline = view.Nodes;
                s.Partial = view.Truncated;
                var data = new JObject { ["elements"] = new JArray(view.Nodes.Values), ["truncated"] = view.Truncated };
                if (args.Value<bool?>("screenshot") != true) return McpToolResult.Success(data);
                if (s.CaptureClock.IsRunning && s.CaptureClock.ElapsedMilliseconds < 2000)
                {
                    data["image"] = "rateLimited";
                    return McpToolResult.Success(data);
                }
                s.CaptureClock.Restart();
                using (var image = await CaptureWindowBitmapAsync(s.Window))
                {
                    if (!s.Current()) return McpToolResult.Error("Target changed during capture.");
                    using (var layout = BlankClient(image) ? RenderLayout(view.Nodes.Values) : null)
                    {
                        data["image"] = layout != null ? "UIA layout (not a screenshot)" : "window screenshot";
                        var encoded = BitmapToBase64WithMime(layout ?? image);
                        var result = McpToolResult.Success(data);
                        result.Content.AddRange(McpToolResult.Image(encoded.base64, encoded.mimeType).Content);
                        return result;
                    }
                }
            }
            if (id == null)
            {
                var diff = ComputerPolicy.Diff(s.Baseline, view.Nodes);
                diff["truncated"] = view.Truncated || s.Partial;
                diff["timedOut"] = false;
                if (!wait || (bool)diff["hasChanges"]) return McpToolResult.Success(diff);
            }
            else
            {
                var match = view.Nodes.Values.FirstOrDefault(n => (string)n["automationId"] == id);
                if (absent && match == null && view.Truncated) return McpToolResult.Error("Incomplete tree. Absence cannot be confirmed.");
                if ((match == null) == absent) return McpToolResult.Success(new { timedOut = false, element = match });
            }
            if (clock.ElapsedMilliseconds >= timeout) break;
            await Task.Delay(Math.Max(0, Math.Min(500, timeout - (int)clock.ElapsedMilliseconds)));
        } while (clock.ElapsedMilliseconds < timeout);
        return timedOut;
    }

    private static async Task<McpToolResult> ComputerActAsync(VsServiceAccessor accessor, ComputerSession s, JObject args)
    {
        var action = (string)args["action"];
        var id = (string)args["automationId"];
        var physical = new Dictionary<string, InputAction> {
            ["pointerClick"] = InputAction.Click, ["doubleClick"] = InputAction.DoubleClick,
            ["rightClick"] = InputAction.RightClick, ["drag"] = InputAction.Drag, ["key"] = InputAction.SendKeys
        };
        if (action == null) return McpToolResult.Error("Specify an action.");
        bool needsInput = physical.TryGetValue(action, out var kind);
        var input = new JObject();
        if (needsInput)
        {
            if (s.Mode != "interactive")
                return McpToolResult.Error("Physical input disabled. Ask the user before opening an interactive session.");
            if (kind == InputAction.SendKeys)
            {
                var key = (string)args["key"];
                if (!NavigationKeys.Contains(key)) return McpToolResult.Error("Choose a single navigation key.");
                input["keys"] = key;
            }
            else
            {
                var origin = ReadPoint(args, "x", "y");
                var drag = kind == InputAction.Drag;
                input[drag ? "startX" : "x"] = origin.X;
                input[drag ? "startY" : "y"] = origin.Y;
                if (drag)
                {
                    var end = ReadPoint(args, "endX", "endY");
                    input["endX"] = end.X;
                    input["endY"] = end.Y;
                }
            }
            var request = action + " " + input.ToString(Newtonsoft.Json.Formatting.None);
            var state = await accessor.RunOnUIThreadAsync(() =>
            {
                if (!s.Current()) return "expired";
                var approval = s.Consent.Request(request, $"PID {s.Pid} / {request}");
                if (approval != "approved") return approval;
                if (GetForegroundWindow() != s.Window) return "awaitingFocus";
                return ComputerPolicy.CanSend(s.Mode, GetForegroundWindow() == s.Window, s.Consent.TryConsume(request), s.Current()) ? "ready" : "denied";
            });
            if (state != "ready") return McpToolResult.Success(new { performed = false, approval = state });
            input["allowPhysicalInput"] = true;
        }
        else if (string.IsNullOrWhiteSpace(id)) return McpToolResult.Error("Specify a unique automationId.");
        if (!needsInput && GetForegroundWindow() == s.Window && !ComputerPolicy.IsIsolated(DesktopOf(s.Window)))
            return McpToolResult.Error("The target is in use. Wait for the user to switch away or use the isolated desktop.");
        var target = new InputTarget { Pid = s.Pid, Window = s.Window, StillValid = () =>
            s.Current() && (needsInput || GetForegroundWindow() != s.Window || ComputerPolicy.IsIsolated(DesktopOf(s.Window))) };
        if (action == "click" || action == "setValue")
        {
            if (action == "setValue" && args["text"]?.Type != JTokenType.String)
                return McpToolResult.Error("Specify replacement text.");
            return await RunPatternAsync(target, id, null, action == "click" ? null : (string)args["text"],
                McpToolResult.Success(new { performed = true, action, method = "UIA" }));
        }
        return await RunUiaWithTimeoutAsync(() =>
        {
            if (!InputGate.Wait(0)) return McpToolResult.Error("Another input operation is in progress.");
            try
            {
                target.Check();
                if (needsInput) return WithDpiAwareness(() => ApplyInput(target, input, kind));
                var matches = AutomationElement.FromHandle(s.Window).FindAll(TreeScope.Descendants,
                    new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty, s.Pid),
                        new PropertyCondition(AutomationElement.AutomationIdProperty, id)));
                if (matches.Count != 1) return McpToolResult.Error("Expected exactly one matching control.");
                var e = matches[0];
                if (!e.Current.IsEnabled || e.Current.IsPassword) return McpToolResult.Error("Disabled or protected control.");
                switch (action)
                {
                    case "toggle" when e.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle):
                        target.Check();
                        ((TogglePattern)toggle).Toggle();
                        break;
                    case "select" when e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var select):
                        target.Check();
                        ((SelectionItemPattern)select).Select();
                        break;
                    case "scroll":
                        var steps = args.Value<int?>("clicks") ?? -1;
                        if (steps < -10 || steps > 10 || steps == 0 || !Scroll(target, e, steps, args.Value<bool?>("horizontal") ?? false))
                            return McpToolResult.Error("Use a scrollable element and 1..10 steps in either direction.");
                        break;
                    default: return McpToolResult.Error("Unsupported UIA action or missing argument. No physical fallback.");
                }
                return McpToolResult.Success(new { performed = true, action, method = "UIA" });
            }
            finally { InputGate.Release(); }
        });
    }
}

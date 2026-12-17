using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using Newtonsoft.Json.Linq;
using VsMcp.Extension.Services;
using VsMcp.Shared.Protocol;
using static VsMcp.Extension.Tools.NativeMethods;

namespace VsMcp.Extension.Tools;

public static partial class UiTools
{
    private enum InputAction { Click, DoubleClick, RightClick, Drag, MouseWheel, SetValue, Invoke, SendKeys }
    private static readonly SemaphoreSlim InputGate = new SemaphoreSlim(1, 1);

    private sealed class InputStopped : Exception
    {
        internal InputStopped(string message) : base(message) { }
    }

    private sealed class InputTarget
    {
        private readonly int _generation = Volatile.Read(ref _inputGeneration);
        internal int Pid;
        internal IntPtr Window;
        internal Func<bool> StillValid;
        internal readonly Stopwatch Clock = Stopwatch.StartNew();

        internal bool HasTimeFor(int delay = 0) =>
            UiInputPolicy.HasTimeFor(Clock.ElapsedMilliseconds, delay, UiaTimeoutSeconds * 1000);

        internal void Check()
        {
            if (!HasTimeFor())
                throw new InputStopped("Input deadline reached. Check the target before issuing another action.");
            if (_generation != Volatile.Read(ref _inputGeneration) || !Owned(Window) || StillValid?.Invoke() == false)
                throw new InputStopped("The debuggee window is unavailable.");
        }

        private bool Owned(IntPtr hwnd) => hwnd != IntPtr.Zero && Pid > 0 &&
            GetWindowThreadProcessId(hwnd, out uint owner) != 0 && owner == (uint)Pid;

        private bool InWindow(IntPtr hwnd) => Owned(hwnd) && GetAncestor(hwnd, 2) == Window;

        internal IntPtr Focus()
        {
            Check();
            var thread = GetWindowThreadProcessId(Window, out _);
            var info = new GUITHREADINFO { size = Marshal.SizeOf(typeof(GUITHREADINFO)) };
            if (thread == 0 || GetForegroundWindow() != Window || !GetGUIThreadInfo(thread, ref info) ||
                info.active != Window || !InWindow(info.focus) ||
                (info.capture != IntPtr.Zero && !InWindow(info.capture)) || info.menuOwner != IntPtr.Zero)
                throw new InputStopped("Physical input requires the debuggee window to already have foreground focus.");
            return info.focus;
        }

        internal IntPtr At(POINT point)
        {
            Check();
            var hit = WindowFromPoint(point);
            if (!GetWindowRect(Window, out var rect) || !UiInputPolicy.ContainsPoint(rect.Left, rect.Top, rect.Right, rect.Bottom, point.X, point.Y) || !InWindow(hit))
                throw new InputStopped("The topmost window at the point could not be verified as the debuggee.");
            return hit;
        }
    }

    private static async Task<McpToolResult> RunInputAsync(VsServiceAccessor accessor, JObject args, InputAction action)
    {
        if (_computer != null)
            return McpToolResult.Error("Use computer_act for the pinned session or close it first.");
        if (args.Value<bool?>("blockInput") == true)
            return McpToolResult.Error("blockInput=true is unsupported. User input must remain enabled.");
        var target = new InputTarget { StillValid = () => _computer == null };
        try
        {
            target.Pid = await accessor.RunOnUIThreadAsync(() => GetDebuggeeProcessId(accessor))
                .ConfigureAwait(false);
            if (target.Pid <= 0) throw new InputStopped("A running local debuggee is required.");
            using (var process = Process.GetProcessById(target.Pid))
                target.Window = process.MainWindowHandle;
            target.Check();
            var result = await DispatchInputAsync(target, args, action);
            var wait = Math.Min(args.Value<int?>("waitMs") ?? 0, 10000);
            if (!result.IsError && wait > 0)
                await Task.Delay(wait);
            return result;
        }
        catch (InputStopped ex) { return McpToolResult.Error(ex.Message); }
        catch (Exception)
        {
            // Provider exceptions may contain the text passed to SetValue.
            return McpToolResult.Error("UI operation could not be confirmed. Check the target state before issuing another action.");
        }
    }

    private static Task<McpToolResult> DispatchInputAsync(InputTarget target, JObject args, InputAction action)
    {
        var id = args.Value<string>("automationId");
        var name = args.Value<string>("name");
        bool hasId = !string.IsNullOrEmpty(id);
        if (action == InputAction.SetValue || (action == InputAction.SendKeys && hasId))
        {
            var text = args[action == InputAction.SetValue ? "value" : "text"];
            if (!hasId || text?.Type != JTokenType.String || args["keys"] != null)
                return Task.FromResult(McpToolResult.Error("Specify automationId and a replacement string only."));
            return RunPatternAsync(target, id, null, (string)text,
                McpToolResult.Success(new { method = "ValuePattern", automationId = id }));
        }
        if (action == InputAction.Invoke || (action == InputAction.Click && (hasId || !string.IsNullOrEmpty(name))))
        {
            if (!hasId && action == InputAction.Invoke)
                return Task.FromResult(McpToolResult.Error("Specify automationId."));
            bool fallback = action == InputAction.Click &&
                UiInputPolicy.AllowsPhysicalInput((args["allowPhysicalInput"] as JValue)?.Value);
            return RunPatternAsync(target, id, name, null,
                McpToolResult.Success(new { method = "InvokePattern", identifier = hasId ? id : name }),
                fallback ? () => RunLocalInputAsync(target, args, action) : null);
        }
        return RunLocalInputAsync(target, args, action);
    }

    private static Task<McpToolResult> RunLocalInputAsync(InputTarget target, JObject args, InputAction action) =>
        RunUiaWithTimeoutAsync(() =>
        {
            if (!InputGate.Wait(0)) return McpToolResult.Error("Another input operation is in progress.");
            try { return WithDpiAwareness(() => ApplyInput(target, args, action)); }
            finally { InputGate.Release(); }
        });

    private static McpToolResult ApplyInput(InputTarget target, JObject args, InputAction action)
    {
        target.Check();
        bool physical = UiInputPolicy.AllowsPhysicalInput((args["allowPhysicalInput"] as JValue)?.Value);
        if (action == InputAction.SendKeys)
        {
            RequirePhysical(physical);
            return TypeKeys(target, args);
        }

        string id = args.Value<string>("automationId");
        string name = args.Value<string>("name");
        AutomationElement element = null;
        if (!string.IsNullOrEmpty(id) || !string.IsNullOrEmpty(name))
        {
            var property = !string.IsNullOrEmpty(id) ? AutomationElement.AutomationIdProperty : AutomationElement.NameProperty;
            element = AutomationElement.FromHandle(target.Window).FindFirst(TreeScope.Subtree,
                new AndCondition(new PropertyCondition(property, !string.IsNullOrEmpty(id) ? id : name),
                    new PropertyCondition(AutomationElement.ProcessIdProperty, target.Pid)));
            if (element == null)
                throw new InputStopped("Target element was not found.");
        }

        int clicks = args.Value<int?>("clicks") ?? -3;
        bool horizontal = args.Value<bool?>("horizontal") ?? false;
        if (action == InputAction.MouseWheel)
        {
            if (clicks == 0 || clicks == int.MinValue)
                throw new InputStopped("Invalid wheel count.");
            if (element != null && (args.Value<bool?>("usePattern") ?? true) && Scroll(target, element, clicks, horizontal))
                return McpToolResult.Success(new { method = "ScrollPattern", clicks, horizontal });
        }
        else RequirePhysical(physical);

        var point = action == InputAction.Drag ? ReadPoint(args, "startX", "startY") : ReadPoint(args, element);
        var hit = target.At(point);
        if (action == InputAction.MouseWheel)
        {
            if (point.X < short.MinValue || point.X > short.MaxValue || point.Y < short.MinValue || point.Y > short.MaxValue)
                throw new InputStopped("Wheel coordinates exceed the window message range.");
            int delta = Math.Sign(clicks) * WHEEL_DELTA;
            for (int i = 0; i < Math.Abs(clicks); i++)
            {
                try
                {
                    if (target.At(point) != hit)
                        throw new InputStopped("Wheel target changed.");
                }
                catch (InputStopped ex)
                {
                    throw new InputStopped($"{ex.Message} Posted {i} of {Math.Abs(clicks)} wheel messages.");
                }
                if (!PostMessage(hit, horizontal ? WM_MOUSEHWHEEL : WM_MOUSEWHEEL, (IntPtr)(delta << 16),
                    (IntPtr)((point.Y << 16) | (point.X & 0xffff))))
                {
                    if (i == 0 && physical) break;
                    throw new InputStopped($"Posted {i} of {Math.Abs(clicks)} wheel messages.");
                }
                if (i + 1 == Math.Abs(clicks))
                    return McpToolResult.Success(new { method = "PostMessageWheel", clicks, horizontal, posted = i + 1 });
            }
        }
        return PhysicalPointer(target, args, action, point, clicks, horizontal);
    }

    private static void RequirePhysical(bool allowed)
    {
        if (!allowed)
            throw new InputStopped("This operation requires allowPhysicalInput=true. Use ui_set_value for background text replacement.");
    }

    private static POINT ReadPoint(JObject args, string x, string y)
    {
        if (args.Value<int?>(x) is int px && args.Value<int?>(y) is int py)
            return new POINT { X = px, Y = py };
        throw new InputStopped("Both point coordinates are required.");
    }

    private static POINT ReadPoint(JObject args, AutomationElement element)
    {
        if (element == null) return ReadPoint(args, "x", "y");
        var bounds = element.Current.BoundingRectangle;
        if (bounds.IsEmpty) throw new InputStopped("Element bounds are unavailable.");
        return new POINT { X = checked((int)(bounds.X + bounds.Width / 2)), Y = checked((int)(bounds.Y + bounds.Height / 2)) };
    }

    private static bool Scroll(InputTarget target, AutomationElement element, int clicks, bool horizontal)
    {
        while (element != null && element.Current.ProcessId == target.Pid)
        {
            if (element.TryGetCurrentPattern(ScrollPattern.Pattern, out var obj))
            {
                var pattern = (ScrollPattern)obj;
                if (!(horizontal ? pattern.Current.HorizontallyScrollable : pattern.Current.VerticallyScrollable)) return false;
                var step = clicks > 0 ? ScrollAmount.SmallDecrement : ScrollAmount.SmallIncrement;
                for (int i = 0; i < Math.Abs(clicks); i++)
                {
                    target.Check();
                    try
                    {
                        pattern.Scroll(horizontal ? step : ScrollAmount.NoAmount, horizontal ? ScrollAmount.NoAmount : step);
                    }
                    catch (Exception)
                    {
                        throw new InputStopped($"Completed {i} of {Math.Abs(clicks)} ScrollPattern calls. The last outcome is unknown.");
                    }
                }
                return true;
            }
            element = TreeWalker.ControlViewWalker.GetParent(element);
        }
        return false;
    }

    private static bool CursorAt(POINT expected) => GetCursorPos(out var actual) &&
        actual.X == expected.X && actual.Y == expected.Y;

    private static McpToolResult PhysicalPointer(InputTarget target, JObject args, InputAction action,
        POINT point, int clicks, bool horizontal)
    {
        target.Focus();
        if (!GetCursorPos(out var original))
            throw new InputStopped("Cursor position unavailable.");
        var expected = original;
        bool restore = args.Value<bool?>("restoreCursor") ?? true;
        bool restored = false;
        bool moved = false;
        bool down = false;
        int sent = 0;
        var end = action == InputAction.Drag ? ReadPoint(args, "endX", "endY") : point;
        target.At(end);
        int steps = Math.Max(1, Math.Min(100, args.Value<int?>("steps") ?? 10));
        int delay = Math.Max(1, Math.Min(1000, args.Value<int?>("delayMs") ?? 10));
        if (action == InputAction.Drag && !target.HasTimeFor(steps * delay))
            throw new InputStopped("The requested drag duration exceeds the input deadline.");
        uint press = action == InputAction.RightClick ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN;
        uint release = action == InputAction.RightClick ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP;
        string failure = null;

        void CheckCursor()
        {
            if (!CursorAt(expected))
            {
                restore = false;
                throw new InputStopped("Cursor moved independently. Input stopped.");
            }
        }

        void Verify(POINT destination)
        {
            target.Focus();
            target.At(destination);
            CheckCursor();
        }

        void Move(POINT destination)
        {
            Verify(destination);
            if (!SetCursorPos(destination.X, destination.Y))
                throw new InputStopped("Cursor movement failed.");
            expected = destination;
            moved = true;
            CheckCursor();
        }

        try
        {
            if (GetAsyncKeyState(1) < 0 || GetAsyncKeyState(2) < 0 || GetAsyncKeyState(4) < 0)
                throw new InputStopped("A mouse button is already held.");
            Move(point);
            if (action == InputAction.MouseWheel)
            {
                for (int i = 0; i < Math.Abs(clicks); i++)
                {
                    Verify(point);
                    SendMouse(horizontal ? MOUSEEVENTF_HWHEEL : MOUSEEVENTF_WHEEL, Math.Sign(clicks) * WHEEL_DELTA);
                    sent++;
                }
            }
            else
            {
                int count = action == InputAction.DoubleClick ? 2 : 1;
                for (int i = 0; i < count; i++)
                {
                    Verify(point);
                    SendMouse(press);
                    down = true;
                    sent++;
                    if (action == InputAction.Drag)
                    {
                        for (int step = 1; step <= steps; step++)
                        {
                            if (!target.HasTimeFor(delay))
                                throw new InputStopped("Drag stopped at its input deadline.");
                            Thread.Sleep(delay);
                            Move(new POINT {
                                X = point.X + (int)(((long)end.X - point.X) * step / steps),
                                Y = point.Y + (int)(((long)end.Y - point.Y) * step / steps)
                            });
                        }
                    }
                    Verify(end);
                    SendMouse(release);
                    down = false;
                    sent++;
                }
            }
        }
        catch (InputStopped ex) { failure = ex.Message; }
        finally
        {
            if (down) SendMouse(release);
            if (UiInputPolicy.MayRestoreCursor(restore, moved, target.HasTimeFor(),
                GetForegroundWindow() == target.Window, CursorAt(expected)))
                restored = SetCursorPos(original.X, original.Y) && CursorAt(original);
        }
        if (failure != null)
            return McpToolResult.Error($"{failure} Sent {sent} input events before cleanup. Cursor restored: {restored}.");
        return McpToolResult.Success(new { method = "SendInput", sent, x = point.X, y = point.Y, cursorRestored = restored });
    }

    private static void SendMouse(uint flags, int delta = 0)
    {
        var input = new INPUT { union = new INPUTUNION { mi = new MOUSEINPUT { dwFlags = flags, mouseData = unchecked((uint)delta) } } };
        if (SendInput(1, new[] { input }, Marshal.SizeOf(typeof(INPUT))) != 1)
            throw new InputStopped("Mouse input was rejected by Windows.");
    }

    private static McpToolResult TypeKeys(InputTarget target, JObject args)
    {
        var text = args.Value<string>("text");
        var keys = args.Value<string>("keys");
        if (string.IsNullOrEmpty(text) && string.IsNullOrWhiteSpace(keys))
            throw new InputStopped("Specify keys or text.");
        var initialFocus = target.Focus();
        var logicalFocus = AutomationElement.FocusedElement;
        if (logicalFocus == null || logicalFocus.Current.ProcessId != target.Pid)
            throw new InputStopped("Could not verify keyboard focus.");
        IEnumerable<INPUT[]> batches = string.IsNullOrEmpty(text)
            ? keys.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries).Select(KeyChord).ToArray()
            : text.Select(ch =>
            {
                var key = new INPUT { type = INPUT_KEYBOARD, union = new INPUTUNION {
                    ki = new KEYBDINPUT { wScan = ch, dwFlags = 4 } } };
                var up = key;
                up.union.ki.dwFlags |= KEYEVENTF_KEYUP;
                return new[] { key, up };
            });
        int completed = 0;
        foreach (var batch in batches)
        {
            var focus = AutomationElement.FocusedElement;
            if (focus == null || focus.Current.ProcessId != target.Pid ||
                (!string.IsNullOrEmpty(text) && !Automation.Compare(logicalFocus, focus)))
                throw new InputStopped($"Keyboard focus changed after {completed} batches.");
            foreach (var key in new[] { VK_CONTROL, VK_SHIFT, VK_MENU, VK_LWIN, (ushort)0x5c })
                if (GetAsyncKeyState(key) < 0) throw new InputStopped("A modifier key is already held.");
            var hwnd = target.Focus();
            if (!string.IsNullOrEmpty(text) && hwnd != initialFocus)
                throw new InputStopped($"Keyboard focus changed after {completed} batches.");
            int accepted = (int)SendInput((uint)batch.Length, batch, Marshal.SizeOf(typeof(INPUT)));
            if (accepted != batch.Length)
            {
                var cleanup = PendingKeyReleases(batch, accepted);
                if (cleanup.Length > 0 && SendInput((uint)cleanup.Length, cleanup, Marshal.SizeOf(typeof(INPUT))) != cleanup.Length)
                    throw new InputStopped("Partial keyboard injection. Windows rejected key release cleanup.");
                throw new InputStopped($"Completed {completed} batches. Windows accepted {accepted} of {batch.Length} events in the next batch.");
            }
            completed++;
            Thread.Sleep(string.IsNullOrEmpty(text) ? 30 : 10);
        }
        return McpToolResult.Success(new { method = "SendInput", completed });
    }

    internal static INPUT[] PendingKeyReleases(INPUT[] batch, int accepted)
    {
        var held = new List<INPUT>();
        foreach (var item in batch.Take(accepted))
        {
            if ((item.union.ki.dwFlags & KEYEVENTF_KEYUP) == 0)
                held.Add(item);
            else
                held.RemoveAt(held.Count - 1);
        }
        held.Reverse();
        return held.Select(item => {
            item.union.ki.dwFlags |= KEYEVENTF_KEYUP;
            return item;
        }).ToArray();
    }

    private static INPUT[] KeyChord(string combo)
    {
        var keys = new List<ushort>();
        foreach (string part in combo.ToLowerInvariant().Split('+'))
        {
            ushort key;
            switch (part)
            {
                case "ctrl": case "control": key = VK_CONTROL; break;
                case "alt": key = VK_MENU; break;
                case "shift": key = VK_SHIFT; break;
                case "win": case "windows": key = VK_LWIN; break;
                default:
                    if (!NamedKeys.TryGetValue(part, out key))
                    {
                        if (part.Length != 1 || VkKeyScan(part[0]) < 0)
                            throw new InputStopped("Unknown keyboard shortcut.");
                        key = (ushort)(VkKeyScan(part[0]) & 0xff);
                    }
                    break;
            }
            if (keys.Contains(key)) throw new InputStopped("Duplicate key in shortcut.");
            keys.Add(key);
        }
        var inputs = keys.Select(key => MakeKeyInput(key, false)).ToList();
        keys.Reverse();
        inputs.AddRange(keys.Select(key => MakeKeyInput(key, true)));
        return inputs.ToArray();
    }
}

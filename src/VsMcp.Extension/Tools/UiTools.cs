using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Automation;
using EnvDTE;
using Newtonsoft.Json.Linq;
using VsMcp.Extension.McpServer;
using VsMcp.Extension.Services;
using VsMcp.Shared;
using VsMcp.Shared.Protocol;

using static VsMcp.Extension.Tools.NativeMethods;
namespace VsMcp.Extension.Tools
{
    public static partial class UiTools
    {

        private const int UiaTimeoutSeconds = 30;
        private const int MaxImageDimension = 1920;
        // Base64 overhead is ~1.37x, so 14MB base64 ≈ 10.2MB raw.
        // Claude Code limit is 20MB; keep well under it.
        private const int MaxBase64Length = 14 * 1024 * 1024;

        private static Task<T> RunOnBackgroundSTAAsync<T>(Func<T> func)
        {
            var tcs = new TaskCompletionSource<T>();
            var thread = new System.Threading.Thread(() =>
            {
                try
                {
                    tcs.SetResult(func());
                }
                catch (Exception ex)
                {
                    tcs.SetException(ex);
                }
            });
            thread.SetApartmentState(System.Threading.ApartmentState.STA);
            thread.IsBackground = true;
            thread.Start();
            return tcs.Task;
        }

        private static async Task<T> RunUiaWithTimeoutAsync<T>(Func<T> func)
        {
            var task = RunOnBackgroundSTAAsync(func);
            if (await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(UiaTimeoutSeconds))) != task)
                throw new TimeoutException($"UI Automation timed out after {UiaTimeoutSeconds} seconds. The target application may not be responding.");
            return await task;
        }

        public static void Register(McpToolRegistry registry, VsServiceAccessor accessor)
        {
            RegisterComputer(registry, accessor);
            // UI Capture tools
            registry.Register(
                new McpToolDefinition(
                    "ui_capture_window",
                    "[Windows UIA — desktop app being debugged] Capture a screenshot of the debugged application's main window as a base64 PNG image. For web pages use web_screenshot instead.",
                    SchemaBuilder.Empty()),
                args => UiCaptureWindowAsync(accessor));

            registry.Register(
                new McpToolDefinition(
                    "ui_capture_region",
                    "[Windows UIA — desktop app being debugged] Capture a screenshot of a specific region of the debugged application's window. For web pages use web_screenshot instead.",
                    SchemaBuilder.Create()
                        .AddInteger("x", "X coordinate of the region (relative to window)", required: true)
                        .AddInteger("y", "Y coordinate of the region (relative to window)", required: true)
                        .AddInteger("width", "Width of the region", required: true)
                        .AddInteger("height", "Height of the region", required: true)
                        .Build()),
                args => UiCaptureRegionAsync(accessor, args));

            // UI Automation tools
            registry.Register(
                new McpToolDefinition(
                    "ui_snapshot",
                    "[Windows UIA — desktop app being debugged] Capture a compact semantic snapshot of the debugged application's main window in a single call. " +
                    "Returns a pruned UI Automation tree (omits invisible/boring nodes, includes actionable patterns, " +
                    "state flags, rect, and focused element) plus an optional screenshot. " +
                    "Optimized for autonomous exploration and LLM-driven UI testing; prefer this over ui_get_tree + ui_capture_window. " +
                    "For web pages use web_dom_get + web_screenshot instead.",
                    SchemaBuilder.Create()
                        .AddInteger("depth", "Maximum tree depth (default: 8)")
                        .AddInteger("maxElements", "Maximum total elements in the tree (default: 300)")
                        .AddBoolean("includeScreenshot", "Include a screenshot of the window (default: true)")
                        .AddBoolean("includeOffscreen", "Include elements marked IsOffscreen (default: false)")
                        .AddString("ancestorAutomationId", "Limit the snapshot to the subtree rooted at this AutomationId")
                        .Build()),
                args => UiSnapshotAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "ui_get_tree",
                    "[Windows UIA — desktop app being debugged] Get the raw UI element tree of the debugged application's main window. Prefer ui_snapshot unless you specifically need the unpruned tree. For web pages use web_dom_get instead.",
                    SchemaBuilder.Create()
                        .AddInteger("depth", "Maximum depth of the tree (default: 3)")
                        .AddInteger("maxChildren", "Maximum number of child elements to enumerate per node (default: 50)")
                        .AddInteger("maxElements", "Maximum total number of elements in the tree (default: 500)")
                        .Build()),
                args => UiGetTreeAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "ui_find_elements",
                    "[Windows UIA — desktop app being debugged] Find UI elements matching specified criteria (Name / AutomationId / ClassName / ControlType) in the debugged desktop application. " +
                    "String fields support match modes: 'exact' (default), 'contains' (case-insensitive substring), and 'regex' (case-insensitive). " +
                    "Use 'hasPattern' to require supported UIA patterns (invoke, toggle, select, setvalue, expand). " +
                    "Use 'ancestorAutomationId' to scope the search to the descendants of a specific element. " +
                    "For browser DOM elements use web_dom_query (CSS selectors) instead.",
                    SchemaBuilder.Create()
                        .AddString("name", "Name of the UI element to find")
                        .AddString("nameMatch", "Match mode for 'name': 'exact' (default), 'contains', 'regex'")
                        .AddString("automationId", "AutomationId of the UI element to find")
                        .AddString("automationIdMatch", "Match mode for 'automationId': 'exact' (default), 'contains', 'regex'")
                        .AddString("className", "ClassName of the UI element to find")
                        .AddString("classNameMatch", "Match mode for 'className': 'exact' (default), 'contains', 'regex'")
                        .AddString("controlType", "ControlType programmatic name (e.g. 'ControlType.Button')")
                        .AddString("hasPattern", "Comma-separated list of required UIA patterns: invoke, toggle, select, setvalue, expand")
                        .AddString("ancestorAutomationId", "Limit the search to descendants of the element with this AutomationId")
                        .AddInteger("maxResults", "Maximum number of elements to return (default: 50)")
                        .Build()),
                args => UiFindElementsAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "ui_wait_for_element",
                    "[Windows UIA — desktop app being debugged] Wait until a UI element matching the given criteria reaches the specified state. " +
                    "Polls the UI Automation tree at regular intervals and returns as soon as the condition " +
                    "is met or the timeout elapses. States: 'appears' (default), 'disappears', 'enabled', 'focused'. " +
                    "Use this instead of sleeping after triggering a UI action. " +
                    "Browser DOM has no equivalent wait helper — use web_js_execute with a polling expression.",
                    SchemaBuilder.Create()
                        .AddString("name", "Name of the UI element to match")
                        .AddString("automationId", "AutomationId of the UI element to match")
                        .AddString("className", "ClassName of the UI element to match")
                        .AddString("controlType", "ControlType programmatic name (e.g. 'ControlType.Button')")
                        .AddString("state", "Target state: 'appears' (default), 'disappears', 'enabled', 'focused'")
                        .AddInteger("timeoutMs", "Maximum time to wait in milliseconds (default: 10000)")
                        .AddInteger("pollIntervalMs", "Polling interval in milliseconds (default: 200)")
                        .Build()),
                args => UiWaitForElementAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "ui_wait_idle",
                    "[Windows UIA — desktop app being debugged] Wait until the UI Automation tree stops changing for a quiet period. " +
                    "Useful after triggering an action that may cause asynchronous UI updates (loading, layout, " +
                    "progressive rendering). Returns as soon as the element count is stable for quietMs, " +
                    "or when the timeout is reached.",
                    SchemaBuilder.Create()
                        .AddInteger("quietMs", "How long the tree must be stable to be considered idle (default: 500)")
                        .AddInteger("timeoutMs", "Maximum time to wait in milliseconds (default: 5000)")
                        .AddInteger("pollIntervalMs", "Polling interval in milliseconds (default: 150)")
                        .Build()),
                args => UiWaitIdleAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "ui_get_element",
                    "[Windows UIA — desktop app being debugged] Get detailed properties of a specific UI element by its AutomationId. For browser DOM elements use web_dom_query with returnType='attributes'.",
                    SchemaBuilder.Create()
                        .AddString("automationId", "AutomationId of the UI element", required: true)
                        .Build()),
                args => UiGetElementAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "ui_click",
                    "[Windows UIA — desktop app being debugged] Click a UI element in a Win32/WPF/WinForms application by AutomationId, Name, or screen coordinates. " +
                    "Use a unique AutomationId or a Name matching one invokable element. UIA runs with automatic focus disabled. " +
                    "Physical clicks require allowPhysicalInput=true. The cursor is restored " +
                    "when still controlled by this operation. " +
                    "For clicking DOM elements in a browser page use web_element_click (CSS selector) instead.",
                    SchemaBuilder.Create()
                        .AddString("automationId", "AutomationId of the UI element to click")
                        .AddString("name", "Name of the UI element to click (used if automationId is not provided)")
                        .AddInteger("x", "Screen X coordinate to click (used if automationId and name are not provided)")
                        .AddInteger("y", "Screen Y coordinate to click (used if automationId and name are not provided)")
                        .AddInteger("waitMs", "Milliseconds to wait after clicking (default: 0)")
                        .AddBoolean("restoreCursor", "Restore cursor to its previous position after physical click (default: true)")
                        .AddBoolean("allowPhysicalInput", "Permit physical input only while the target already has foreground focus (default: false)")
                        .AddBoolean("blockInput", "Deprecated. Only false is supported. User input always remains enabled.")
                        .Build()),
                args => RunInputAsync(accessor, args, InputAction.Click));

            registry.Register(
                new McpToolDefinition(
                    "ui_double_click",
                    "[Windows UIA — desktop app being debugged] Double-click a UI element in a desktop app by AutomationId, Name, or screen coordinates. " +
                    "Requires allowPhysicalInput=true and an already focused debuggee. " +
                    "Browser DOM has no double-click helper — use web_js_execute with dispatchEvent('dblclick').",
                    SchemaBuilder.Create()
                        .AddString("automationId", "AutomationId of the UI element to double-click")
                        .AddString("name", "Name of the UI element to double-click (used if automationId is not provided)")
                        .AddInteger("x", "Screen X coordinate to double-click (used if automationId and name are not provided)")
                        .AddInteger("y", "Screen Y coordinate to double-click (used if automationId and name are not provided)")
                        .AddInteger("waitMs", "Milliseconds to wait after double-clicking (default: 0)")
                        .AddBoolean("restoreCursor", "Restore cursor to its previous position after the click (default: true)")
                        .AddBoolean("allowPhysicalInput", "Permit physical input only while the target already has foreground focus (default: false)")
                        .AddBoolean("blockInput", "Deprecated. Only false is supported. User input always remains enabled.")
                        .Build()),
                args => RunInputAsync(accessor, args, InputAction.DoubleClick));

            registry.Register(
                new McpToolDefinition(
                    "ui_right_click",
                    "[Windows UIA — desktop app being debugged] Right-click a UI element in a desktop app by AutomationId, Name, or screen coordinates to open context menus. " +
                    "Requires allowPhysicalInput=true and an already focused debuggee. " +
                    "Browser DOM has no right-click helper — use web_js_execute with dispatchEvent('contextmenu').",
                    SchemaBuilder.Create()
                        .AddString("automationId", "AutomationId of the UI element to right-click")
                        .AddString("name", "Name of the UI element to right-click (used if automationId is not provided)")
                        .AddInteger("x", "Screen X coordinate to right-click (used if automationId and name are not provided)")
                        .AddInteger("y", "Screen Y coordinate to right-click (used if automationId and name are not provided)")
                        .AddInteger("waitMs", "Milliseconds to wait after right-clicking (default: 0)")
                        .AddBoolean("restoreCursor", "Restore cursor to its previous position after the click (default: true)")
                        .AddBoolean("allowPhysicalInput", "Permit physical input only while the target already has foreground focus (default: false)")
                        .AddBoolean("blockInput", "Deprecated. Only false is supported. User input always remains enabled.")
                        .Build()),
                args => RunInputAsync(accessor, args, InputAction.RightClick));

            registry.Register(
                new McpToolDefinition(
                    "ui_drag",
                    "[Windows UIA — desktop app being debugged] Perform a drag-and-drop operation in a desktop app from start coordinates to end coordinates. " +
                    "Requires allowPhysicalInput=true and an already focused debuggee. User cursor movement interrupts the drag. " +
                    "For browser DOM drag use web_js_execute with synthetic drag events.",
                    SchemaBuilder.Create()
                        .AddInteger("startX", "Screen X coordinate of the drag start point", required: true)
                        .AddInteger("startY", "Screen Y coordinate of the drag start point", required: true)
                        .AddInteger("endX", "Screen X coordinate of the drag end point", required: true)
                        .AddInteger("endY", "Screen Y coordinate of the drag end point", required: true)
                        .AddInteger("steps", "Number of intermediate move steps (default: 10)")
                        .AddInteger("delayMs", "Milliseconds to wait between each step (default: 10)")
                        .AddBoolean("restoreCursor", "Restore cursor to its previous position after the drag (default: true)")
                        .AddBoolean("allowPhysicalInput", "Permit physical input only while the target already has foreground focus (default: false)")
                        .AddBoolean("blockInput", "Deprecated. Only false is supported. User input always remains enabled.")
                        .Build()),
                args => RunInputAsync(accessor, args, InputAction.Drag));

            registry.Register(
                new McpToolDefinition(
                    "ui_mouse_wheel",
                    "[Windows UIA — desktop app being debugged] Scroll the mouse wheel over a UI element or screen coordinates in a desktop app. " +
                    "Specify the position by AutomationId, Name, or x/y coordinates. " +
                    "Use 'clicks' to control the amount and direction: positive scrolls up (away from user), " +
                    "negative scrolls down (toward user). One click equals one wheel notch (WHEEL_DELTA=120). " +
                    "Set 'horizontal' to true for horizontal wheel scrolling. " +
                    "By default, when an element is given, ScrollPattern is used (no cursor movement, " +
                    "user's mouse is not disturbed). Otherwise posts wheel messages to the verified target window. " +
                    "Physical wheel fallback requires allowPhysicalInput=true. " +
                    "For scrolling a browser page use web_js_execute with window.scrollBy.",
                    SchemaBuilder.Create()
                        .AddString("automationId", "AutomationId of the UI element to scroll over")
                        .AddString("name", "Name of the UI element to scroll over (used if automationId is not provided)")
                        .AddInteger("x", "Screen X coordinate to scroll at (used if automationId and name are not provided)")
                        .AddInteger("y", "Screen Y coordinate to scroll at (used if automationId and name are not provided)")
                        .AddInteger("clicks", "Number of wheel notches to scroll. Positive = up/left, negative = down/right (default: -3)")
                        .AddBoolean("horizontal", "Send a horizontal wheel event instead of vertical (default: false)")
                        .AddBoolean("usePattern", "Try ScrollPattern first when an element is given (default: true)")
                        .AddBoolean("restoreCursor", "Restore cursor to its previous position after physical wheel events (default: true)")
                        .AddBoolean("allowPhysicalInput", "Permit physical input only while the target already has foreground focus (default: false)")
                        .AddBoolean("blockInput", "Deprecated. Only false is supported. User input always remains enabled.")
                        .AddInteger("waitMs", "Milliseconds to wait after scrolling (default: 0)")
                        .Build()),
                args => RunInputAsync(accessor, args, InputAction.MouseWheel));

            registry.Register(
                new McpToolDefinition(
                    "ui_set_value",
                    "[Windows UIA — desktop app being debugged] Replace a unique enabled, writable, non-password control by AutomationId using ValuePattern with automatic focus disabled. For setting an <input> value in a browser page use web_element_set_value (CSS selector) instead.",
                    SchemaBuilder.Create()
                        .AddString("automationId", "AutomationId of the UI element", required: true)
                        .AddString("value", "The value to set", required: true)
                        .Build()),
                args => RunInputAsync(accessor, args, InputAction.SetValue));

            registry.Register(
                new McpToolDefinition(
                    "ui_invoke",
                    "[Windows UIA — desktop app being debugged] Invoke the default action on a UI element (e.g. click a WPF/WinForms button) using InvokePattern only — requires a unique AutomationId on an enabled non-password element. Automatic focus is disabled. For richer click semantics (Name/coords, physical-click fallback when InvokePattern is unavailable) prefer ui_click. For browser DOM elements use web_element_click instead.",
                    SchemaBuilder.Create()
                        .AddString("automationId", "AutomationId of the UI element", required: true)
                        .Build()),
                args => RunInputAsync(accessor, args, InputAction.Invoke));

            registry.Register(
                new McpToolDefinition(
                    "ui_send_keys",
                    "[Windows UIA — desktop app being debugged] Use automationId and text for background ValuePattern replacement. Physical typing requires allowPhysicalInput=true and sends keyboard input via Win32 SendInput to the debugged desktop application's foreground window. " +
                    "Use 'keys' for key combinations (e.g. 'ctrl+f', 'alt+f4', 'shift+ctrl+s', 'enter', 'f5') " +
                    "or 'text' to type a string of characters. Modifier keys: ctrl, shift, alt, win. " +
                    "Named keys: enter, escape/esc, tab, backspace/bs, delete/del, insert/ins, home, end, " +
                    "pageup/pgup, pagedown/pgdn, up, down, left, right, space, f1-f12. " +
                    "For single characters like 'a', 'A', '1', use keys='a'. Multiple key presses can be separated with spaces: keys='tab tab enter'. " +
                    "For typing into a browser page use web_element_set_value or web_js_execute with KeyboardEvent.",
                    SchemaBuilder.Create()
                        .AddString("keys", "Key combination or sequence to send (e.g. 'ctrl+f', 'alt+tab', 'enter', 'tab tab enter')")
                        .AddString("automationId", "Replace this element's complete value with text using ValuePattern (background).")
                        .AddString("text", "Replacement text with automationId, or characters to type when physical input is allowed")
                        .AddBoolean("allowPhysicalInput", "Required for keyboard injection. For background text replacement use ui_set_value.")
                        .AddInteger("waitMs", "Milliseconds to wait after sending keys (default: 0)")
                        .Build()),
                args => RunInputAsync(accessor, args, InputAction.SendKeys));
        }

        #region Debuggee Window Handle

        private static IntPtr GetDebuggeeWindowHandle(VsServiceAccessor accessor) =>
            ResolveDebuggeeWindow(accessor).hwnd;

        private static (int pid, IntPtr hwnd) ResolveDebuggeeWindow(VsServiceAccessor accessor)
        {
            var pid = GetDebuggeeProcessId(accessor);
            if (pid == 0) return (0, IntPtr.Zero);
            using (var process = System.Diagnostics.Process.GetProcessById(pid))
                return (pid, process.MainWindowHandle);
        }

        private static int GetDebuggeeProcessId(VsServiceAccessor accessor)
        {
            var dte = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory
                .Run(() => accessor.GetDteAsync());

            var debugger = dte.Debugger;
            if (debugger.CurrentMode == dbgDebugMode.dbgDesignMode)
                return 0;

            var processes = debugger.DebuggedProcesses;
            var count = processes?.Count ?? 0;
            if (count == 0)
                return 0;

            var processIds = new int[count];
            for (var index = 0; index < count; index++)
                processIds[index] = processes.Item(index + 1).ProcessID;
            var selectedPid = count > 1 ? debugger.CurrentProcess?.ProcessID : null;
            return UiInputPolicy.SelectDebuggeeProcessId(processIds, selectedPid);
        }

        private static AutomationElement FindFirstInProcess(int pid, Condition condition)
        {
            var pidCondition = new PropertyCondition(AutomationElement.ProcessIdProperty, pid);
            var combined = new AndCondition(pidCondition, condition);
            return AutomationElement.RootElement.FindFirst(TreeScope.Descendants, combined);
        }


        #endregion

        #region UI Capture

        private static async Task<McpToolResult> UiCaptureWindowAsync(VsServiceAccessor accessor)
        {
            var hwnd = await accessor.RunOnUIThreadAsync(() => GetDebuggeeWindowHandle(accessor));
            if (hwnd == IntPtr.Zero)
                return McpToolResult.Error("No debugged process found or it has no visible window. Make sure debugging is active.");

            var bitmap = await CaptureWindowBitmapAsync(hwnd);
            if (bitmap == null)
                return McpToolResult.Error("Failed to capture window");

            using (bitmap)
            {
                var (base64, mimeType) = BitmapToBase64WithMime(bitmap);
                return McpToolResult.Image(base64, mimeType);
            }
        }

        private static async Task<McpToolResult> UiCaptureRegionAsync(VsServiceAccessor accessor, JObject args)
        {
            var x = args.Value<int>("x");
            var y = args.Value<int>("y");
            var width = args.Value<int>("width");
            var height = args.Value<int>("height");

            if (width <= 0 || height <= 0)
                return McpToolResult.Error("Width and height must be positive values");

            var hwnd = await accessor.RunOnUIThreadAsync(() => GetDebuggeeWindowHandle(accessor));
            if (hwnd == IntPtr.Zero)
                return McpToolResult.Error("No debugged process found or it has no visible window. Make sure debugging is active.");

            var fullBitmap = await CaptureWindowBitmapAsync(hwnd);
            if (fullBitmap == null)
                return McpToolResult.Error("Failed to capture window");

            using (fullBitmap)
            {
                // Clamp region to captured bitmap bounds
                int clampedX = Math.Max(0, Math.Min(x, fullBitmap.Width - 1));
                int clampedY = Math.Max(0, Math.Min(y, fullBitmap.Height - 1));
                int clampedW = Math.Min(width, fullBitmap.Width - clampedX);
                int clampedH = Math.Min(height, fullBitmap.Height - clampedY);

                if (clampedW <= 0 || clampedH <= 0)
                    return McpToolResult.Error("Specified region is outside the window bounds");

                using (var regionBitmap = new Bitmap(clampedW, clampedH, PixelFormat.Format32bppArgb))
                {
                    using (var g = Graphics.FromImage(regionBitmap))
                    {
                        g.DrawImage(fullBitmap,
                            new Rectangle(0, 0, clampedW, clampedH),
                            new Rectangle(clampedX, clampedY, clampedW, clampedH),
                            GraphicsUnit.Pixel);
                    }

                    var (base64, mimeType) = BitmapToBase64WithMime(regionBitmap);
                    return McpToolResult.Image(base64, mimeType);
                }
            }
        }

        /// <summary>
        /// Captures the full window bitmap. Tries WGC first (works even when
        /// the window is covered), falls back to PrintWindow.
        /// </summary>
        private static async Task<Bitmap> CaptureWindowBitmapAsync(IntPtr hwnd)
        {
            // Try Windows.Graphics.Capture first
            if (WgcCaptureHelper.IsSupported)
            {
                try
                {
                    var bitmap = await WgcCaptureHelper.CaptureWindowAsync(hwnd);
                    if (bitmap != null)
                        return bitmap;
                }
                catch
                {
                    // Fall through to PrintWindow
                }
            }

            // Fallback: PrintWindow (may fail when the window is occluded or
            // the app's UI thread is frozen, e.g. during a debug break).
            // Use a timeout to avoid hanging indefinitely.
            var printTask = Task.Run(() => CaptureWithPrintWindow(hwnd));
            if (await Task.WhenAny(printTask, Task.Delay(3000)) == printTask)
                return await printTask;

            // PrintWindow timed out (likely debug break). Return null.
            return null;
        }

        private static Bitmap CaptureWithPrintWindow(IntPtr hwnd)
        {
            return WithDpiAwareness(() =>
            {
                if (!GetWindowRect(hwnd, out RECT rect))
                    return (Bitmap)null;

                int width = rect.Right - rect.Left;
                int height = rect.Bottom - rect.Top;
                if (width <= 0 || height <= 0)
                    return (Bitmap)null;

                var bitmap = new Bitmap(width, height, PixelFormat.Format32bppArgb);
                using (var graphics = Graphics.FromImage(bitmap))
                {
                    IntPtr hdc = graphics.GetHdc();
                    PrintWindow(hwnd, hdc, PW_RENDERFULLCONTENT);
                    graphics.ReleaseHdc(hdc);
                }
                return bitmap;
            });
        }

        private static Bitmap ResizeIfNeeded(Bitmap bitmap)
        {
            int w = bitmap.Width;
            int h = bitmap.Height;
            if (w <= MaxImageDimension && h <= MaxImageDimension)
                return null;

            double scale = Math.Min((double)MaxImageDimension / w, (double)MaxImageDimension / h);
            int newW = (int)(w * scale);
            int newH = (int)(h * scale);

            var resized = new Bitmap(newW, newH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(resized))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(bitmap, 0, 0, newW, newH);
            }
            return resized;
        }

        private static (string base64, string mimeType) BitmapToBase64WithMime(Bitmap bitmap)
        {
            using (var resized = ResizeIfNeeded(bitmap))
            {
                var target = resized ?? bitmap;

                // Try PNG first
                string base64 = EncodeToBase64(target, ImageFormat.Png);
                if (base64.Length <= MaxBase64Length)
                    return (base64, "image/png");

                // PNG too large — fall back to JPEG (quality 85)
                base64 = EncodeJpeg(target, 85);
                if (base64.Length <= MaxBase64Length)
                    return (base64, "image/jpeg");

                // Still too large — progressively shrink until it fits
                var current = target;
                Bitmap shrunk = null;
                try
                {
                    foreach (int maxDim in new[] { 1440, 1280, 1024, 800 })
                    {
                        shrunk?.Dispose();
                        shrunk = ShrinkTo(current, maxDim);
                        base64 = EncodeJpeg(shrunk, 80);
                        if (base64.Length <= MaxBase64Length)
                            return (base64, "image/jpeg");
                    }
                    // Last resort — return whatever we have
                    return (base64, "image/jpeg");
                }
                finally
                {
                    shrunk?.Dispose();
                }
            }
        }

        private static string EncodeToBase64(Bitmap bmp, ImageFormat format)
        {
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, format);
                return Convert.ToBase64String(ms.ToArray());
            }
        }

        private static string EncodeJpeg(Bitmap bmp, int quality)
        {
            var encoder = GetEncoder(ImageFormat.Jpeg);
            var encoderParams = new EncoderParameters(1);
            encoderParams.Param[0] = new EncoderParameter(Encoder.Quality, (long)quality);
            using (var ms = new MemoryStream())
            {
                bmp.Save(ms, encoder, encoderParams);
                return Convert.ToBase64String(ms.ToArray());
            }
        }

        private static ImageCodecInfo GetEncoder(ImageFormat format)
        {
            foreach (var codec in ImageCodecInfo.GetImageDecoders())
            {
                if (codec.FormatID == format.Guid)
                    return codec;
            }
            return null;
        }

        private static Bitmap ShrinkTo(Bitmap bitmap, int maxDim)
        {
            int w = bitmap.Width;
            int h = bitmap.Height;
            double scale = Math.Min((double)maxDim / w, (double)maxDim / h);
            if (scale >= 1.0) scale = 1.0;
            int newW = (int)(w * scale);
            int newH = (int)(h * scale);

            var result = new Bitmap(newW, newH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(result))
            {
                g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
                g.DrawImage(bitmap, 0, 0, newW, newH);
            }
            return result;
        }

        #endregion

        #region UI Automation

        private static async Task<McpToolResult> UiGetTreeAsync(VsServiceAccessor accessor, JObject args)
        {
            var maxDepth = args.Value<int?>("depth") ?? 3;
            var maxChildren = args.Value<int?>("maxChildren") ?? 50;
            var maxElements = args.Value<int?>("maxElements") ?? 500;

            var hwnd = await accessor.RunOnUIThreadAsync(() => GetDebuggeeWindowHandle(accessor));
            if (hwnd == IntPtr.Zero)
                return McpToolResult.Error("No debugged process found or it has no visible window. Make sure debugging is active.");

            try
            {
                int elementCount = 0;
                var capturedCount = 0;
                var tree = await RunUiaWithTimeoutAsync(() =>
                {
                    var root = AutomationElement.FromHandle(hwnd);
                    var result = BuildElementTree(root, 0, maxDepth,
                        maxChildren, maxElements, ref elementCount);
                    capturedCount = elementCount;
                    return result;
                });
                return McpToolResult.Success(new { tree, totalElements = capturedCount });
            }
            catch (TimeoutException ex)
            {
                return McpToolResult.Error(ex.Message);
            }
        }

        private static async Task<McpToolResult> UiSnapshotAsync(VsServiceAccessor accessor, JObject args)
        {
            var depth = args.Value<int?>("depth") ?? 8;
            var maxElements = args.Value<int?>("maxElements") ?? 300;
            var includeScreenshot = args.Value<bool?>("includeScreenshot") ?? true;
            var includeOffscreen = args.Value<bool?>("includeOffscreen") ?? false;
            var ancestorAutomationId = args.Value<string>("ancestorAutomationId");

            var target = await accessor.RunOnUIThreadAsync(() => ResolveDebuggeeWindow(accessor));
            var hwnd = target.hwnd;
            if (hwnd == IntPtr.Zero)
                return McpToolResult.Error("No debugged process found or it has no visible window. Make sure debugging is active.");

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            Dictionary<string, object> payload;
            try
            {
                payload = await RunUiaWithTimeoutAsync(() =>
                {
                    var root = AutomationElement.FromHandle(hwnd);
                    var scopeRoot = root;

                    if (!string.IsNullOrEmpty(ancestorAutomationId))
                    {
                        var condition = new PropertyCondition(AutomationElement.AutomationIdProperty, ancestorAutomationId);
                        var found = root.FindFirst(TreeScope.Descendants, condition);
                        if (found != null)
                            scopeRoot = found;
                    }

                    var stats = new CompactTreeStats();
                    var rootNode = BuildCompactNode(scopeRoot, includeOffscreen, stats, forceKeep: true)
                        ?? new Dictionary<string, object> { ["role"] = "Window" };

                    var childNodes = new List<object>();
                    try
                    {
                        var child = TreeWalker.ControlViewWalker.GetFirstChild(scopeRoot);
                        while (child != null && stats.Captured < maxElements)
                        {
                            var built = BuildCompactSubtree(child, 1, depth, maxElements, includeOffscreen, stats);
                            if (built != null && built.Count > 0)
                                childNodes.AddRange(built);
                            child = TreeWalker.ControlViewWalker.GetNextSibling(child);
                        }
                    }
                    catch { }

                    if (childNodes.Count > 0)
                        rootNode["children"] = childNodes;

                    var rect = root.Current.BoundingRectangle;
                    Dictionary<string, object> focus = null;
                    try
                    {
                        var focused = AutomationElement.FocusedElement;
                        if (focused != null && focused.Current.ProcessId == target.pid && root.Current.ProcessId == target.pid)
                        {
                            focus = new Dictionary<string, object>
                            {
                                ["automationId"] = focused.Current.AutomationId,
                                ["name"] = focused.Current.Name,
                                ["role"] = ShortRoleName(focused.Current.ControlType),
                            };
                        }
                    }
                    catch { }

                    return new Dictionary<string, object>
                    {
                        ["window"] = new Dictionary<string, object>
                        {
                            ["title"] = root.Current.Name,
                            ["className"] = root.Current.ClassName,
                            ["bounds"] = rect.IsEmpty
                                ? null
                                : (object)new[] { (int)rect.X, (int)rect.Y, (int)rect.Width, (int)rect.Height },
                            ["focused"] = focus,
                        },
                        ["tree"] = rootNode,
                        ["stats"] = new Dictionary<string, object>
                        {
                            ["captured"] = stats.Captured,
                            ["pruned"] = stats.Pruned,
                            ["offscreenSkipped"] = stats.OffscreenSkipped,
                            ["truncated"] = stats.Truncated,
                        },
                    };
                });
            }
            catch (TimeoutException ex)
            {
                return McpToolResult.Error(ex.Message);
            }

            stopwatch.Stop();
            if (payload["stats"] is Dictionary<string, object> statsDict)
                statsDict["elapsedMs"] = stopwatch.ElapsedMilliseconds;

            string imageBase64 = null;
            string imageMime = null;
            if (includeScreenshot)
            {
                try
                {
                    var bitmap = await CaptureWindowBitmapAsync(hwnd);
                    if (bitmap != null)
                    {
                        using (bitmap)
                        {
                            var (b64, mime) = BitmapToBase64WithMime(bitmap);
                            imageBase64 = b64;
                            imageMime = mime;
                        }
                    }
                }
                catch { }
            }

            var json = Newtonsoft.Json.JsonConvert.SerializeObject(payload, Newtonsoft.Json.Formatting.Indented);
            var result = new McpToolResult
            {
                Content = new List<McpContent>
                {
                    new McpContent { Type = "text", Text = json },
                },
            };
            if (imageBase64 != null)
            {
                result.Content.Add(new McpContent
                {
                    Type = "image",
                    Data = imageBase64,
                    MimeType = imageMime,
                });
            }
            return result;
        }

        private static async Task<McpToolResult> UiWaitForElementAsync(VsServiceAccessor accessor, JObject args)
        {
            var name = args.Value<string>("name");
            var automationId = args.Value<string>("automationId");
            var className = args.Value<string>("className");
            var controlTypeName = args.Value<string>("controlType");
            var state = (args.Value<string>("state") ?? "appears").ToLowerInvariant();
            var timeoutMs = args.Value<int?>("timeoutMs") ?? 10000;
            var pollIntervalMs = args.Value<int?>("pollIntervalMs") ?? 200;

            if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(automationId)
                && string.IsNullOrEmpty(className) && string.IsNullOrEmpty(controlTypeName))
            {
                return McpToolResult.Error("At least one search criterion must be provided (name, automationId, className, or controlType)");
            }
            if (timeoutMs < 0) timeoutMs = 0;
            if (pollIntervalMs < 50) pollIntervalMs = 50;

            ControlType controlType = null;
            if (!string.IsNullOrEmpty(controlTypeName))
            {
                controlType = ParseControlType(controlTypeName);
                if (controlType == null)
                    return McpToolResult.Error($"Unknown controlType: {controlTypeName}");
            }

            if (state != "appears" && state != "disappears" && state != "enabled" && state != "focused")
                return McpToolResult.Error($"Unknown state: {state}. Expected one of: appears, disappears, enabled, focused");

            var pid = await accessor.RunOnUIThreadAsync(() => GetDebuggeeProcessId(accessor));
            if (pid == 0)
                return McpToolResult.Error("No debugged process found. Make sure debugging is active.");

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();

            Dictionary<string, object> matchInfo = null;
            bool conditionMet = false;

            while (true)
            {
                try
                {
                    var result = await RunUiaWithTimeoutAsync(() =>
                    {
                        var element = FindFirstMatchingInProcess(pid, name, automationId, className, controlType);
                        if (element == null)
                            return (Match: (Dictionary<string, object>)null, Met: state == "disappears");

                        bool met;
                        switch (state)
                        {
                            case "appears":
                                met = true;
                                break;
                            case "disappears":
                                met = false;
                                break;
                            case "enabled":
                                met = element.Current.IsEnabled;
                                break;
                            case "focused":
                                try { met = element.Current.HasKeyboardFocus; }
                                catch { met = false; }
                                break;
                            default:
                                met = false;
                                break;
                        }

                        return (Match: BuildElementInfo(element), Met: met);
                    });

                    matchInfo = result.Match;
                    conditionMet = result.Met;
                }
                catch (TimeoutException)
                {
                    // Single UIA probe timed out; keep polling until the overall timeout.
                }

                if (conditionMet)
                    break;
                if (stopwatch.ElapsedMilliseconds >= timeoutMs)
                    break;

                await Task.Delay(pollIntervalMs);
            }

            stopwatch.Stop();
            return McpToolResult.Success(new
            {
                found = conditionMet,
                state,
                elapsedMs = stopwatch.ElapsedMilliseconds,
                element = matchInfo,
            });
        }

        private static async Task<McpToolResult> UiWaitIdleAsync(VsServiceAccessor accessor, JObject args)
        {
            var quietMs = args.Value<int?>("quietMs") ?? 500;
            var timeoutMs = args.Value<int?>("timeoutMs") ?? 5000;
            var pollIntervalMs = args.Value<int?>("pollIntervalMs") ?? 150;

            if (quietMs < 50) quietMs = 50;
            if (pollIntervalMs < 50) pollIntervalMs = 50;
            if (timeoutMs < quietMs) timeoutMs = quietMs;

            var pid = await accessor.RunOnUIThreadAsync(() => GetDebuggeeProcessId(accessor));
            if (pid == 0)
                return McpToolResult.Error("No debugged process found. Make sure debugging is active.");

            var stopwatch = System.Diagnostics.Stopwatch.StartNew();
            int lastCount = -1;
            long lastChangeMs = 0;
            bool idle = false;

            while (true)
            {
                int count;
                try
                {
                    count = await RunUiaWithTimeoutAsync(() => CountElementsInProcess(pid));
                }
                catch (TimeoutException)
                {
                    count = lastCount; // treat as unchanged
                }

                if (count != lastCount)
                {
                    lastCount = count;
                    lastChangeMs = stopwatch.ElapsedMilliseconds;
                }
                else if (lastCount >= 0 && stopwatch.ElapsedMilliseconds - lastChangeMs >= quietMs)
                {
                    idle = true;
                    break;
                }

                if (stopwatch.ElapsedMilliseconds >= timeoutMs)
                    break;

                await Task.Delay(pollIntervalMs);
            }

            stopwatch.Stop();
            return McpToolResult.Success(new
            {
                idle,
                elapsedMs = stopwatch.ElapsedMilliseconds,
                finalElementCount = lastCount,
            });
        }

        private static AutomationElement FindFirstMatchingInProcess(int pid,
            string name, string automationId, string className, ControlType controlType)
        {
            var conditions = new List<Condition>
            {
                new PropertyCondition(AutomationElement.ProcessIdProperty, pid),
            };
            if (!string.IsNullOrEmpty(name))
                conditions.Add(new PropertyCondition(AutomationElement.NameProperty, name));
            if (!string.IsNullOrEmpty(automationId))
                conditions.Add(new PropertyCondition(AutomationElement.AutomationIdProperty, automationId));
            if (!string.IsNullOrEmpty(className))
                conditions.Add(new PropertyCondition(AutomationElement.ClassNameProperty, className));
            if (controlType != null)
                conditions.Add(new PropertyCondition(AutomationElement.ControlTypeProperty, controlType));

            Condition combined = conditions.Count == 1
                ? conditions[0]
                : new AndCondition(conditions.ToArray());

            return AutomationElement.RootElement.FindFirst(TreeScope.Descendants, combined);
        }

        private static int CountElementsInProcess(int pid)
        {
            var pidCondition = new PropertyCondition(AutomationElement.ProcessIdProperty, pid);
            var root = AutomationElement.RootElement.FindFirst(TreeScope.Children, pidCondition);
            if (root == null)
                return 0;

            int count = 0;
            CountWalk(root, ref count);
            return count;
        }

        private static void CountWalk(AutomationElement element, ref int count)
        {
            if (element == null) return;
            count++;
            if (count > 5000) return; // safety cap for idle polling
            try
            {
                var child = TreeWalker.ControlViewWalker.GetFirstChild(element);
                while (child != null && count <= 5000)
                {
                    CountWalk(child, ref count);
                    child = TreeWalker.ControlViewWalker.GetNextSibling(child);
                }
            }
            catch { }
        }

        private static async Task<McpToolResult> UiFindElementsAsync(VsServiceAccessor accessor, JObject args)
        {
            var name = args.Value<string>("name");
            var automationId = args.Value<string>("automationId");
            var className = args.Value<string>("className");
            var controlType = args.Value<string>("controlType");
            var nameMatchStr = args.Value<string>("nameMatch");
            var automationIdMatchStr = args.Value<string>("automationIdMatch");
            var classNameMatchStr = args.Value<string>("classNameMatch");
            var hasPatternStr = args.Value<string>("hasPattern");
            var ancestorAutomationId = args.Value<string>("ancestorAutomationId");
            var maxResults = args.Value<int?>("maxResults") ?? 50;

            if (maxResults < 1) maxResults = 1;
            if (maxResults > 1000) maxResults = 1000;

            if (string.IsNullOrEmpty(name) && string.IsNullOrEmpty(automationId)
                && string.IsNullOrEmpty(className) && string.IsNullOrEmpty(controlType)
                && string.IsNullOrEmpty(hasPatternStr))
            {
                return McpToolResult.Error("At least one search criterion must be provided (name, automationId, className, controlType, or hasPattern)");
            }

            McpServer.McpRequestRouter.Log("[FindElements] getting PID via RunOnUIThreadAsync...");
            var pid = await accessor.RunOnUIThreadAsync(() => GetDebuggeeProcessId(accessor));
            McpServer.McpRequestRouter.Log($"[FindElements] PID={pid}");
            if (pid == 0)
                return McpToolResult.Error("No debugged process found. Make sure debugging is active.");

            // Pre-parse ControlType
            ControlType ct = null;
            if (!string.IsNullOrEmpty(controlType))
            {
                ct = ParseControlType(controlType);
                if (ct == null)
                    return McpToolResult.Error($"Unknown ControlType: '{controlType}'");
            }

            var criteria = new FindCriteria
            {
                Name = name,
                NameMode = string.IsNullOrEmpty(name) ? StringMatchMode.Any : ParseMatchMode(nameMatchStr, StringMatchMode.Exact),
                AutomationId = automationId,
                AutomationIdMode = string.IsNullOrEmpty(automationId) ? StringMatchMode.Any : ParseMatchMode(automationIdMatchStr, StringMatchMode.Exact),
                ClassName = className,
                ClassNameMode = string.IsNullOrEmpty(className) ? StringMatchMode.Any : ParseMatchMode(classNameMatchStr, StringMatchMode.Exact),
                ControlType = ct,
            };

            try
            {
                if (criteria.NameMode == StringMatchMode.Regex)
                    criteria.NameRegex = SearchRegex.Create(name, RegexOptions.IgnoreCase);
                if (criteria.AutomationIdMode == StringMatchMode.Regex)
                    criteria.AutomationIdRegex = SearchRegex.Create(automationId, RegexOptions.IgnoreCase);
                if (criteria.ClassNameMode == StringMatchMode.Regex)
                    criteria.ClassNameRegex = SearchRegex.Create(className, RegexOptions.IgnoreCase);
            }
            catch (ArgumentException ex)
            {
                return McpToolResult.Error($"Invalid regex: {ex.Message}");
            }

            if (!string.IsNullOrEmpty(hasPatternStr))
            {
                criteria.RequiredPatterns = new HashSet<string>(
                    hasPatternStr.Split(new[] { ',', ' ', ';' }, StringSplitOptions.RemoveEmptyEntries)
                                 .Select(s => s.Trim().ToLowerInvariant()),
                    StringComparer.OrdinalIgnoreCase);
                foreach (var p in criteria.RequiredPatterns)
                {
                    if (p != "invoke" && p != "toggle" && p != "select" && p != "setvalue" && p != "value" && p != "expand")
                        return McpToolResult.Error($"Unknown pattern: '{p}'. Expected: invoke, toggle, select, setvalue, expand");
                }
            }

            var results = new List<Dictionary<string, object>>();
            var resultsLock = new object();
            var cts = new CancellationTokenSource();
            var cancellationToken = cts.Token;

            bool Search()
            {
                IEnumerable<AutomationElement> roots;
                var pidCondition = new PropertyCondition(AutomationElement.ProcessIdProperty, pid);
                var processWindows = AutomationElement.RootElement.FindAll(TreeScope.Children, pidCondition);
                McpServer.McpRequestRouter.Log($"[FindElements STA] FindAll done, {processWindows.Count} windows found");

                if (!string.IsNullOrEmpty(ancestorAutomationId))
                {
                    // Scope the ancestor lookup to the debuggee's top-level windows.
                    // RootElement.FindFirst(TreeScope.Descendants, ...) walks the entire desktop
                    // and is known to silently miss deeply-nested elements, so walk each window
                    // subtree explicitly. Use FindAll because a single AutomationId may resolve
                    // to multiple elements (e.g. an offscreen placeholder plus the real control);
                    // walking all of them yields a useful union instead of missing the real one.
                    var ancestorIdCondition = new PropertyCondition(AutomationElement.AutomationIdProperty, ancestorAutomationId);
                    var ancestors = new List<AutomationElement>();
                    foreach (AutomationElement w in processWindows)
                    {
                        if (cancellationToken.IsCancellationRequested)
                            return false;

                        if (string.Equals(w.Current.AutomationId ?? string.Empty, ancestorAutomationId, StringComparison.Ordinal))
                        {
                            ancestors.Add(w);
                        }
                        var matches = w.FindAll(TreeScope.Descendants, ancestorIdCondition);
                        foreach (AutomationElement m in matches)
                            ancestors.Add(m);
                    }

                    if (ancestors.Count == 0)
                    {
                        McpServer.McpRequestRouter.Log($"[FindElements STA] ancestorAutomationId '{ancestorAutomationId}' not found in debuggee");
                        return false;
                    }
                    McpServer.McpRequestRouter.Log($"[FindElements STA] ancestorAutomationId '{ancestorAutomationId}' resolved to {ancestors.Count} element(s)");
                    roots = ancestors;
                }
                else
                {
                    var list = new List<AutomationElement>();
                    foreach (AutomationElement w in processWindows) list.Add(w);
                    roots = list;
                }

                foreach (var root in roots)
                {
                    if (cancellationToken.IsCancellationRequested)
                        break;

                    lock (resultsLock)
                    {
                        if (results.Count >= maxResults)
                            break;
                    }

                    McpServer.McpRequestRouter.Log("[FindElements STA] walking root tree...");
                    WalkAndFindElements(root, criteria, maxResults, results, resultsLock, cancellationToken);
                    McpServer.McpRequestRouter.Log($"[FindElements STA] walk done, {results.Count} results so far");
                }

                McpServer.McpRequestRouter.Log($"[FindElements STA] search complete, {results.Count} total results");
                return true;
            }

            Task<bool> searchTask = null;
            bool timedOut = false;
            try
            {
                McpServer.McpRequestRouter.Log("[FindElements] starting STA search thread...");
                searchTask = RunOnBackgroundSTAAsync(Search);
                McpServer.McpRequestRouter.Log($"[FindElements] awaiting Task.WhenAny ({UiaTimeoutSeconds}s timeout)...");

                timedOut = await Task.WhenAny(searchTask, Task.Delay(TimeSpan.FromSeconds(UiaTimeoutSeconds))) != searchTask;
                if (timedOut)
                {
                    cts.Cancel();
                    McpServer.McpRequestRouter.Log("[FindElements] TIMED OUT, cancellation requested");
                }
                else
                {
                    McpServer.McpRequestRouter.Log("[FindElements] search task completed before timeout");
                    await searchTask;
                }
            }
            catch (RegexMatchTimeoutException)
            {
                return McpToolResult.Error("Regex match timed out");
            }
            finally
            {
                if (searchTask == null || (!timedOut && searchTask.IsCompleted))
                {
                    cts.Dispose();
                }
                else
                {
                    // A UI Automation call can outlive the timeout and still use the token.
                    _ = searchTask.ContinueWith(completed =>
                    {
                        _ = completed.Exception;
                        cts.Dispose();
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                }
            }

            List<Dictionary<string, object>> snapshot;
            lock (resultsLock)
            {
                snapshot = new List<Dictionary<string, object>>(results);
            }
            McpServer.McpRequestRouter.Log($"[FindElements] snapshot={snapshot.Count}, timedOut={timedOut}, returning result");

            if (timedOut && snapshot.Count == 0)
            {
                return McpToolResult.Error(
                    $"UI Automation timed out after {UiaTimeoutSeconds} seconds with no results found. The target application may have a complex UI tree.");
            }

            return McpToolResult.Success(new
            {
                count = snapshot.Count,
                elements = snapshot,
                timedOut,
                maxResults
            });
        }

        private static async Task<McpToolResult> UiGetElementAsync(VsServiceAccessor accessor, JObject args)
        {
            var automationId = args.Value<string>("automationId");
            if (string.IsNullOrEmpty(automationId))
                return McpToolResult.Error("Parameter 'automationId' is required");

            var pid = await accessor.RunOnUIThreadAsync(() => GetDebuggeeProcessId(accessor));
            if (pid == 0)
                return McpToolResult.Error("No debugged process found. Make sure debugging is active.");

            try
            {
                return await RunUiaWithTimeoutAsync(() =>
                {
                    var condition = new PropertyCondition(AutomationElement.AutomationIdProperty, automationId);
                    var element = FindFirstInProcess(pid, condition);

                    if (element == null)
                        return McpToolResult.Error($"Element with AutomationId '{automationId}' not found");

                    var info = BuildElementInfo(element);

                    // Add supported patterns
                    var patterns = new List<string>();
                    foreach (var pattern in element.GetSupportedPatterns())
                    {
                        patterns.Add(pattern.ProgrammaticName);
                    }
                    info["supportedPatterns"] = patterns;

                    // Add value if ValuePattern is supported
                    try
                    {
                        if (element.TryGetCurrentPattern(ValuePattern.Pattern, out object valPattern))
                        {
                            var vp = (ValuePattern)valPattern;
                            info["value"] = vp.Current.Value;
                            info["isReadOnly"] = vp.Current.IsReadOnly;
                        }
                    }
                    catch { }

                    // Add toggle state if TogglePattern is supported
                    try
                    {
                        if (element.TryGetCurrentPattern(TogglePattern.Pattern, out object togPattern))
                        {
                            var tp = (TogglePattern)togPattern;
                            info["toggleState"] = tp.Current.ToggleState.ToString();
                        }
                    }
                    catch { }

                    // Add selection state if SelectionItemPattern is supported
                    try
                    {
                        if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out object selPattern))
                        {
                            var sp = (SelectionItemPattern)selPattern;
                            info["isSelected"] = sp.Current.IsSelected;
                        }
                    }
                    catch { }

                    return McpToolResult.Success(info);
                });
            }
            catch (TimeoutException ex)
            {
                return McpToolResult.Error(ex.Message);
            }
        }

        private static INPUT MakeKeyInput(ushort vk, bool keyUp)
        {
            var scan = (ushort)MapVirtualKey(vk, MAPVK_VK_TO_VSC);
            return new INPUT
            {
                type = INPUT_KEYBOARD,
                union = new INPUTUNION
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = scan,
                        dwFlags = keyUp ? KEYEVENTF_KEYUP : 0,
                        time = 0,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
        }

        #endregion

        #region Helpers

        /// <summary>
        /// Executes an action with Per-Monitor DPI Awareness V2 context,
        /// ensuring all Win32 coordinate APIs use physical pixel coordinates.
        /// </summary>
        private static T WithDpiAwareness<T>(Func<T> action)
        {
            var prev = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
            try
            {
                return action();
            }
            finally
            {
                if (prev != IntPtr.Zero)
                    SetThreadDpiAwarenessContext(prev);
            }
        }

        private static Dictionary<string, object> BuildElementInfo(AutomationElement element)
        {
            var rect = element.Current.BoundingRectangle;
            return new Dictionary<string, object>
            {
                ["name"] = element.Current.Name,
                ["automationId"] = element.Current.AutomationId,
                ["className"] = element.Current.ClassName,
                ["controlType"] = element.Current.ControlType.ProgrammaticName,
                ["bounds"] = rect.IsEmpty ? null : $"{(int)rect.X},{(int)rect.Y},{(int)rect.Width},{(int)rect.Height}",
                ["isEnabled"] = element.Current.IsEnabled,
            };
        }

        private static object BuildElementTree(AutomationElement element, int depth, int maxDepth,
            int maxChildren, int maxElements, ref int elementCount)
        {
            var info = BuildElementInfo(element);
            elementCount++;

            if (elementCount > maxElements)
            {
                info["truncated"] = true;
                return info;
            }

            if (depth < maxDepth)
            {
                var children = new List<object>();
                bool childrenTruncated = false;
                try
                {
                    var child = TreeWalker.ControlViewWalker.GetFirstChild(element);
                    int childCount = 0;
                    while (child != null && childCount < maxChildren && elementCount <= maxElements)
                    {
                        children.Add(BuildElementTree(child, depth + 1, maxDepth,
                            maxChildren, maxElements, ref elementCount));
                        child = TreeWalker.ControlViewWalker.GetNextSibling(child);
                        childCount++;
                    }
                    if (child != null)
                        childrenTruncated = true;
                }
                catch { }

                if (children.Count > 0)
                    info["children"] = children;
                if (childrenTruncated)
                    info["childrenTruncated"] = true;
            }

            return info;
        }

        private sealed class CompactTreeStats
        {
            public int Captured;
            public int Pruned;
            public int OffscreenSkipped;
            public bool Truncated;
        }

        private static List<object> BuildCompactSubtree(AutomationElement element, int depth, int maxDepth,
            int maxElements, bool includeOffscreen, CompactTreeStats stats)
        {
            if (stats.Captured >= maxElements)
            {
                stats.Truncated = true;
                return new List<object>();
            }

            var node = BuildCompactNode(element, includeOffscreen, stats, forceKeep: false);

            var childNodes = new List<object>();
            if (depth < maxDepth)
            {
                try
                {
                    var child = TreeWalker.ControlViewWalker.GetFirstChild(element);
                    while (child != null && stats.Captured < maxElements)
                    {
                        var built = BuildCompactSubtree(child, depth + 1, maxDepth, maxElements, includeOffscreen, stats);
                        if (built != null && built.Count > 0)
                            childNodes.AddRange(built);
                        child = TreeWalker.ControlViewWalker.GetNextSibling(child);
                    }
                }
                catch { }
            }

            if (node == null)
            {
                // Parent pruned — promote children to grandparent.
                return childNodes;
            }

            if (childNodes.Count > 0)
                node["children"] = childNodes;
            return new List<object> { node };
        }

        private static Dictionary<string, object> BuildCompactNode(AutomationElement element,
            bool includeOffscreen, CompactTreeStats stats, bool forceKeep)
        {
            try
            {
                var current = element.Current;

                if (!forceKeep && !includeOffscreen && current.IsOffscreen)
                {
                    stats.OffscreenSkipped++;
                    return null;
                }

                var role = ShortRoleName(current.ControlType);
                var name = current.Name ?? string.Empty;
                var autoId = current.AutomationId ?? string.Empty;

                var actions = new List<string>();
                object patternObj;
                if (element.TryGetCurrentPattern(InvokePattern.Pattern, out patternObj)) actions.Add("invoke");
                if (element.TryGetCurrentPattern(TogglePattern.Pattern, out patternObj)) actions.Add("toggle");
                if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out patternObj)) actions.Add("select");
                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out patternObj)) actions.Add("setvalue");
                if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out patternObj)) actions.Add("expand");

                bool boring =
                    actions.Count == 0 &&
                    string.IsNullOrEmpty(name) &&
                    string.IsNullOrEmpty(autoId) &&
                    (role == "Pane" || role == "Group" || role == "Custom" || role == "Thumb" || role == "ScrollBar" || role == "Separator");

                if (!forceKeep && boring)
                {
                    stats.Pruned++;
                    return null;
                }

                stats.Captured++;

                var node = new Dictionary<string, object>
                {
                    ["role"] = role,
                };
                if (!string.IsNullOrEmpty(autoId)) node["id"] = autoId;
                if (!string.IsNullOrEmpty(name)) node["name"] = name;

                if (element.TryGetCurrentPattern(ValuePattern.Pattern, out var vpObj) && vpObj is ValuePattern vp)
                {
                    var val = vp.Current.Value;
                    if (!string.IsNullOrEmpty(val)) node["value"] = val;
                }

                var flags = new List<string>();
                if (!current.IsEnabled) flags.Add("disabled");
                if (current.IsOffscreen) flags.Add("offscreen");
                try { if (current.HasKeyboardFocus) flags.Add("focused"); } catch { }
                if (element.TryGetCurrentPattern(TogglePattern.Pattern, out var tpObj) && tpObj is TogglePattern tp)
                {
                    if (tp.Current.ToggleState == ToggleState.On) flags.Add("checked");
                }
                if (element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var sipObj) && sipObj is SelectionItemPattern sip)
                {
                    if (sip.Current.IsSelected) flags.Add("selected");
                }
                if (element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var ecpObj) && ecpObj is ExpandCollapsePattern ecp)
                {
                    if (ecp.Current.ExpandCollapseState == ExpandCollapseState.Expanded) flags.Add("expanded");
                }
                if (flags.Count > 0) node["state"] = string.Join(",", flags);

                var rect = current.BoundingRectangle;
                if (!rect.IsEmpty)
                    node["rect"] = new[] { (int)rect.X, (int)rect.Y, (int)rect.Width, (int)rect.Height };

                if (actions.Count > 0) node["actions"] = actions;

                return node;
            }
            catch
            {
                return null;
            }
        }

        private static string ShortRoleName(ControlType type)
        {
            if (type == null) return "Unknown";
            var name = type.ProgrammaticName;
            var dot = name.IndexOf('.');
            return dot >= 0 ? name.Substring(dot + 1) : name;
        }

        private enum StringMatchMode { Any, Exact, Contains, Regex }

        private sealed class FindCriteria
        {
            public string Name;
            public StringMatchMode NameMode;
            public Regex NameRegex;

            public string AutomationId;
            public StringMatchMode AutomationIdMode;
            public Regex AutomationIdRegex;

            public string ClassName;
            public StringMatchMode ClassNameMode;
            public Regex ClassNameRegex;

            public ControlType ControlType;
            public HashSet<string> RequiredPatterns;
        }

        private static StringMatchMode ParseMatchMode(string s, StringMatchMode fallback)
        {
            if (string.IsNullOrEmpty(s)) return fallback;
            switch (s.ToLowerInvariant())
            {
                case "exact": return StringMatchMode.Exact;
                case "contains": return StringMatchMode.Contains;
                case "regex": return StringMatchMode.Regex;
                default: return fallback;
            }
        }

        private static bool MatchString(string actual, string target, StringMatchMode mode, Regex regex)
        {
            if (mode == StringMatchMode.Any) return true;
            if (actual == null) actual = string.Empty;
            switch (mode)
            {
                case StringMatchMode.Exact:
                    return actual == (target ?? string.Empty);
                case StringMatchMode.Contains:
                    return actual.IndexOf(target ?? string.Empty, StringComparison.OrdinalIgnoreCase) >= 0;
                case StringMatchMode.Regex:
                    return regex != null && regex.IsMatch(actual);
                default:
                    return true;
            }
        }

        private static bool HasPatternByName(AutomationElement element, string patternName)
        {
            try
            {
                object obj;
                switch (patternName)
                {
                    case "invoke": return element.TryGetCurrentPattern(InvokePattern.Pattern, out obj);
                    case "toggle": return element.TryGetCurrentPattern(TogglePattern.Pattern, out obj);
                    case "select": return element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out obj);
                    case "value":
                    case "setvalue": return element.TryGetCurrentPattern(ValuePattern.Pattern, out obj);
                    case "expand": return element.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out obj);
                    default: return false;
                }
            }
            catch
            {
                return false;
            }
        }

        private static bool MatchesCriteria(AutomationElement element, FindCriteria c)
        {
            try
            {
                if (!MatchString(element.Current.Name, c.Name, c.NameMode, c.NameRegex))
                    return false;
                if (!MatchString(element.Current.AutomationId, c.AutomationId, c.AutomationIdMode, c.AutomationIdRegex))
                    return false;
                if (!MatchString(element.Current.ClassName, c.ClassName, c.ClassNameMode, c.ClassNameRegex))
                    return false;
                if (c.ControlType != null && !Equals(element.Current.ControlType, c.ControlType))
                    return false;
                if (c.RequiredPatterns != null && c.RequiredPatterns.Count > 0)
                {
                    foreach (var p in c.RequiredPatterns)
                    {
                        if (!HasPatternByName(element, p))
                            return false;
                    }
                }
                return true;
            }
            catch (Exception ex) when (!(ex is RegexMatchTimeoutException))
            {
                return false;
            }
        }

        private static void WalkAndFindElements(
            AutomationElement element,
            FindCriteria criteria,
            int maxResults, List<Dictionary<string, object>> results, object resultsLock,
            CancellationToken ct)
        {
            if (ct.IsCancellationRequested)
                return;

            if (MatchesCriteria(element, criteria))
            {
                try
                {
                    var info = BuildElementInfo(element);
                    lock (resultsLock)
                    {
                        if (results.Count >= maxResults)
                            return;
                        results.Add(info);
                        if (results.Count >= maxResults)
                            return;
                    }
                }
                catch { }
            }

            // Check again before descending
            lock (resultsLock)
            {
                if (results.Count >= maxResults)
                    return;
            }

            try
            {
                var child = TreeWalker.ControlViewWalker.GetFirstChild(element);
                while (child != null)
                {
                    if (ct.IsCancellationRequested)
                        return;

                    lock (resultsLock)
                    {
                        if (results.Count >= maxResults)
                            return;
                    }

                    WalkAndFindElements(child, criteria, maxResults, results, resultsLock, ct);

                    child = TreeWalker.ControlViewWalker.GetNextSibling(child);
                }
            }
            catch (Exception ex) when (!(ex is RegexMatchTimeoutException)) { }
        }

        private static ControlType ParseControlType(string controlTypeName)
        {
            // Support both "ControlType.Button" and "Button" formats
            var name = controlTypeName;
            if (name.StartsWith("ControlType."))
                name = name.Substring("ControlType.".Length);

            var field = typeof(ControlType).GetField(name, System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            return field?.GetValue(null) as ControlType;
        }

        #endregion
    }
}

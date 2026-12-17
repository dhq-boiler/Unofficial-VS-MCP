using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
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
        private static readonly string[] EventKinds = { "breakpoint", "exception", "process_exit", "step", "break", "session_end", "hang_detected" };
        private static readonly DebugEventMonitor Monitor = new DebugEventMonitor();
        private static DebuggerEvents _observationEvents;

        private static void RegisterDebugEvents(McpToolRegistry registry, VsServiceAccessor accessor)
        {
            const string patternDescription = "Case-insensitive regex to filter the last 8192 characters of the Debug pane";
            var schema = OutputLineSearch.AddOptions(SchemaBuilder.Create()
                .AddInteger("timeoutMs", "Maximum wait in milliseconds (default 30000, range 0 to 60000)")
                .AddBoolean("includeCallstack", "Include call stack at a matching break")
                .AddBoolean("includeLocals", "Include local variables at a matching break and arguments on exception (default true on exception)")
                .AddBoolean("includeDebugOutput", "Include Debug output in exception snapshots (default true)")
                .AddBoolean("includeSource", "Include source context in exception snapshots (default true)")
                .AddBoolean("includeScreenshot", "Attach a debuggee window image on exception when available"),
                 "debugOutputPattern", patternDescription);
            schema["properties"]["timeoutMs"]["minimum"] = 0;
            schema["properties"]["timeoutMs"]["maximum"] = 60000;
            schema["properties"]["events"] = new JObject
            {
                ["type"] = "array", ["minItems"] = 1,
                ["description"] = "Event kinds to wait for (default all). process_exit means the debug session ended with EndProgram.",
                ["items"] = new JObject { ["type"] = "string", ["enum"] = new JArray(EventKinds) }
            };
            registry.Register(new McpToolDefinition("debug_wait_for_event",
                "Wait for a debugger stop, session end or active GUI hang without resuming. An existing matching stop or hang returns immediately. hang_detected includes incidentId for debug_get_incident. Exception events include a diagnostic snapshot. Exception property evaluation via GetExpression may execute debuggee code and cause side effects.", schema),
                args => WaitForEventAsync(accessor, args));
            registry.Register(new McpToolDefinition("debug_exception_snapshot",
                "Collect bounded diagnostics at the current exception stop, including source, stack, frame variables and Debug output. Exception property evaluation via GetExpression may execute debuggee code and cause side effects.",
                OutputLineSearch.AddOptions(SchemaBuilder.Create()
                    .AddBoolean("includeDebugOutput", "Include Debug output in exception snapshots (default true)")
                    .AddBoolean("includeSource", "Include source context in exception snapshots (default true)")
                    .AddBoolean("includeScreenshot", "Attach a debuggee window image when available"),
                    "debugOutputPattern", patternDescription)),
                args => ExceptionSnapshotAsync(accessor, args));
        }

        internal static void StartObserving(DTE2 dte)
        {
            if (_observationEvents != null) return;
            try
            {
                _observationEvents = dte.Events.DebuggerEvents;
                _observationEvents.OnEnterBreakMode += OnObservedBreak;
                _observationEvents.OnEnterDesignMode += OnObservedEnd;
                _observationEvents.OnEnterRunMode += OnObservedRun;
                if (dte.Debugger.CurrentMode == dbgDebugMode.dbgBreakMode)
                    Monitor.Publish(BreakEvent(dte.Debugger.LastBreakReason));
            }
            catch (Exception ex)
            {
                StopObserving();
                System.Diagnostics.Debug.WriteLine(ex);
            }
        }

        internal static void StopObserving()
        {
            StopWatchdog("observerStopped");
            UiTools.StopUiaWorker();
            UiTools.EndComputerSession();
            FocusGuard.Release();
            FocusAuditor.SetEnabled(false);
            if (_observationEvents == null) return;
            try { _observationEvents.OnEnterBreakMode -= OnObservedBreak; } catch { }
            try { _observationEvents.OnEnterDesignMode -= OnObservedEnd; } catch { }
            try { _observationEvents.OnEnterRunMode -= OnObservedRun; } catch { }
            _observationEvents = null;
            Monitor.Resume();
        }

        private static DebugStopEvent BreakEvent(dbgEventReason reason)
        {
            string kind;
            switch (reason)
            {
                case dbgEventReason.dbgEventReasonExceptionThrown:
                case dbgEventReason.dbgEventReasonExceptionNotHandled: kind = "exception"; break;
                case dbgEventReason.dbgEventReasonBreakpoint: kind = "breakpoint"; break;
                case dbgEventReason.dbgEventReasonStep: kind = "step"; break;
                default: kind = "break"; break;
            }
            return new DebugStopEvent(kind, reason.ToString());
        }

        private static void OnObservedBreak(dbgEventReason reason, ref dbgExecutionAction action)
        {
            WatchdogModeChanged("break");
            UiTools.StopUiaWorker();
            UiTools.EndComputerSession();
            FocusGuard.ReleaseAfterBreak();
            Monitor.Publish(BreakEvent(reason));
        }

        private static void OnObservedRun(dbgEventReason reason)
        {
            WatchdogModeChanged("running");
            Monitor.Resume();
        }

        private static void OnObservedEnd(dbgEventReason reason)
        {
            StopWatchdog("sessionEnded");
            UiTools.StopUiaWorker();
            UiTools.EndComputerSession();
            FocusGuard.Release();
            Monitor.Publish(new DebugStopEvent(reason == dbgEventReason.dbgEventReasonEndProgram ? "process_exit" : "session_end", reason.ToString()));
        }

        private static string ParseDebugSearch(JObject args, out OutputLineSearch search)
        {
            var error = OutputLineSearch.Parse(args, "debugOutputPattern", out search);
            if (error != null) return error;
            if (args["includeDebugOutput"] != null && args["includeDebugOutput"].Type != JTokenType.Boolean)
                return "includeDebugOutput must be a boolean";
            return search.HasPattern && args.Value<bool?>("includeDebugOutput") == false
                ? "debugOutputPattern requires includeDebugOutput" : null;
        }

        private static void ReadDebugOutput(DTE2 dte, JObject data)
        {
            Read(data, "debugOutput", () =>
            {
                var doc = OutputTools.FindPane(dte.ToolWindows.OutputWindow, "Debug").TextDocument;
                var start = doc.EndPoint.CreateEditPoint();
                start.CharLeft(Math.Min(8192, start.AbsoluteCharOffset - 1));
                return start.GetText(doc.EndPoint);
            });
        }

        private static async Task FilterDebugOutputAsync(JObject data, OutputLineSearch search)
        {
            if (!search.HasPattern) return;
            var output = (string)data["debugOutput"];
            if (output == null)
            {
                data["debugOutputMessage"] = "Debug output unavailable.";
                return;
            }
            try
            {
                var filtered = await Task.Run(() => search.Apply(output)).ConfigureAwait(false);
                data["debugOutput"] = filtered.Content;
                data["debugOutputMatchedLines"] = filtered.Matches;
                if (filtered.Matches == 0) data["debugOutputMessage"] = "No matching lines.";
            }
            catch (RegexMatchTimeoutException)
            {
                data["debugOutput"] = null;
                data["debugOutputMessage"] = "Regex match timed out.";
            }
        }

        private static async Task<McpToolResult> WaitForEventAsync(VsServiceAccessor accessor, JObject args)
        {
            var error = ParseDebugSearch(args, out var search);
            if (error != null) return McpToolResult.Error(error);
            var kinds = new HashSet<string>(EventKinds);
            if (args["events"] != null)
            {
                if (!(args["events"] is JArray events) || events.Count == 0 ||
                    events.Any(x => x.Type != JTokenType.String || !kinds.Contains((string)x)))
                    return McpToolResult.Error("events must be a nonempty array of supported event names");
                kinds.IntersectWith(events.Values<string>());
            }
            int timeout = 30000;
            if (args["timeoutMs"] != null && (args["timeoutMs"].Type != JTokenType.Integer ||
                !int.TryParse(args["timeoutMs"].ToString(), out timeout) || timeout < 0 || timeout > 60000))
                return McpToolResult.Error("timeoutMs must be an integer from 0 to 60000");

            var dte = await accessor.GetDteAsync();
            var observing = await accessor.RunOnUIThreadAsync(() =>
            {
                StartObserving(dte);
                return _observationEvents != null;
            });
            if (!observing) return McpToolResult.Error("Visual Studio debugger event subscription unavailable");
            var item = await Monitor.WaitAsync(kinds, timeout).ConfigureAwait(false);
            var data = item == null
                ? new JObject { ["timedOut"] = true, ["timeoutMs"] = timeout }
                : new JObject { ["timedOut"] = false, ["event"] = item.Kind, ["reason"] = item.Reason };
            if (item?.Kind == "hang_detected") data["incidentId"] = item.Reason;
            if (item == null || item.Kind == "hang_detected" || item.Kind == "process_exit" || item.Kind == "session_end")
            {
                if (search.HasPattern)
                {
                    await accessor.RunOnUIThreadAsync(() => ReadDebugOutput(dte, data));
                    await FilterDebugOutputAsync(data, search);
                }
                return McpToolResult.Success(data);
            }
            var diagnostic = await accessor.RunOnUIThreadAsync(() =>
            {
                if (!Monitor.IsCurrent(item) || dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode)
                {
                    data["unavailable"] = "Debugger has left the matched stop";
                    return IntPtr.Zero;
                }
                if (item.Kind == "exception")
                {
                    data["snapshot"] = CollectSnapshot(dte, args, args.Value<bool?>("includeCallstack") ?? true,
                        args.Value<bool?>("includeLocals") ?? true);
                }
                else
                {
                    if (search.HasPattern) ReadDebugOutput(dte, data);
                    if (args.Value<bool>("includeCallstack")) Read(data, "callstack", () => Stack(dte.Debugger));
                    if (args.Value<bool>("includeLocals")) Read(data, "locals", () => Variables(dte.Debugger.CurrentStackFrame.Locals));
                }
                return item.Kind == "exception" && args.Value<bool>("includeScreenshot") ? CaptureHandle(dte.Debugger) : IntPtr.Zero;
            });
            await FilterDebugOutputAsync(data["snapshot"] as JObject ?? data, search);
            return await WithImageAsync(data, diagnostic, item.Kind == "exception" && args.Value<bool>("includeScreenshot"));
        }

        private static async Task<McpToolResult> ExceptionSnapshotAsync(VsServiceAccessor accessor, JObject args)
        {
            var error = ParseDebugSearch(args, out var search);
            if (error != null) return McpToolResult.Error(error);
            var dte = await accessor.GetDteAsync();
            var screenshot = args.Value<bool>("includeScreenshot");
            var result = await accessor.RunOnUIThreadAsync(() =>
            {
                if (dte.Debugger.CurrentMode != dbgDebugMode.dbgBreakMode || BreakEvent(dte.Debugger.LastBreakReason).Kind != "exception")
                    return (data: (JObject)null, hwnd: IntPtr.Zero);
                return (data: CollectSnapshot(dte, args), hwnd: screenshot ? CaptureHandle(dte.Debugger) : IntPtr.Zero);
            });
            if (result.data == null) return McpToolResult.Error("Debugger must be stopped on an exception");
            await FilterDebugOutputAsync(result.data, search);
            return await WithImageAsync(result.data, result.hwnd, screenshot);
        }

        private static IntPtr CaptureHandle(Debugger debugger)
        {
            try
            {
                using (var process = System.Diagnostics.Process.GetProcessById(debugger.CurrentProcess.ProcessID))
                    return process.MainWindowHandle;
            }
            catch { return IntPtr.Zero; }
        }

        private static async Task<McpToolResult> WithImageAsync(JObject data, IntPtr hwnd, bool requested)
        {
            if (requested && hwnd != IntPtr.Zero)
            {
                try
                {
                    using (var image = await WgcCaptureHelper.CaptureWindowAsync(hwnd).ConfigureAwait(false))
                    {
                        if (image == null) throw new InvalidOperationException("Window capture unavailable");
                        double scale = Math.Min(1.0, 800.0 / Math.Max(image.Width, image.Height));
                        using (var thumb = new Bitmap(image, Math.Max(1, (int)(image.Width * scale)), Math.Max(1, (int)(image.Height * scale))))
                        using (var stream = new MemoryStream())
                        {
                            thumb.Save(stream, ImageFormat.Jpeg);
                            if (stream.Length <= 256 * 1024)
                            {
                                var result = McpToolResult.Success(data);
                                result.Content.Add(new McpContent { Type = "image", MimeType = "image/jpeg", Data = Convert.ToBase64String(stream.ToArray()) });
                                return result;
                            }
                        }
                    }
                }
                catch (Exception ex) { System.Diagnostics.Debug.WriteLine(ex); }
            }
            if (requested) data["screenshotUnavailable"] = true;
            return McpToolResult.Success(data);
        }

        private static string Limit(string value, int limit = 512) =>
            value != null && value.Length > limit ? value.Substring(0, limit) + "…" : value;

        private static void Read(JObject data, string key, Func<JToken> read)
        {
            try { data[key] = read(); }
            catch { data[key] = null; }
        }

        private static JObject CollectSnapshot(DTE2 dte, JObject args, bool includeCallstack = true, bool includeLocals = true)
        {
            var debugger = dte.Debugger;
            var data = new JObject();
            Read(data, "reason", () => debugger.LastBreakReason.ToString());
            var exception = new JObject();
            Read(exception, "type", () => Evaluate(debugger, "$exception", true));
            Read(exception, "message", () => Evaluate(debugger, "$exception.Message"));
            var inner = new JObject();
            Read(inner, "type", () => Evaluate(debugger, "$exception.InnerException", true));
            Read(inner, "message", () => Evaluate(debugger, "$exception.InnerException.Message"));
            exception["inner"] = inner;
            data["exception"] = exception;
            if (includeCallstack) Read(data, "callstack", () => Stack(debugger));
            if (includeLocals)
            {
                Read(data, "arguments", () => Variables(debugger.CurrentStackFrame.Arguments));
                Read(data, "locals", () => Variables(debugger.CurrentStackFrame.Locals));
            }
            Read(data, "thread", () => new JObject { ["id"] = debugger.CurrentThread.ID, ["name"] = Limit(debugger.CurrentThread.Name) });
            if (args.Value<bool?>("includeSource") ?? true) Read(data, "source", () => Source(dte, debugger.CurrentStackFrame));
            if (args.Value<bool?>("includeDebugOutput") ?? true)
                ReadDebugOutput(dte, data);
            return data;
        }

        private static string Evaluate(Debugger debugger, string text, bool type = false)
        {
            var expression = debugger.GetExpression(text, false, 500);
            if (expression == null || !expression.IsValidValue) return null;
            if (type && (expression.Value == "null" || expression.Value == "Nothing")) return null;
            return Limit(type ? expression.Type : expression.Value);
        }

        private static JArray Variables(Expressions expressions)
        {
            var values = new JArray();
            foreach (Expression entry in expressions)
            {
                var value = new JObject();
                Read(value, "name", () => Limit(entry.Name));
                Read(value, "type", () => Limit(entry.Type));
                Read(value, "value", () => Limit(entry.Value));
                values.Add(value);
                if (values.Count >= 32) break;
            }
            return values;
        }

        private static JArray Stack(Debugger debugger) => Stack(debugger.CurrentThread);

        private static JArray Stack(EnvDTE.Thread thread)
        {
            var frames = new JArray();
            foreach (StackFrame frame in thread.StackFrames)
            {
                var entry = new JObject();
                Read(entry, "functionName", () => Limit(frame.FunctionName));
                Read(entry, "fileName", () => Limit(DebugHelpers.TryGetFrameFileName(frame)));
                Read(entry, "line", () => DebugHelpers.TryGetFrameLine(frame));
                frames.Add(entry);
                if (frames.Count >= 32) break;
            }
            return frames;
        }

        private static JObject Source(DTE2 dte, StackFrame frame)
        {
            var path = DebugHelpers.TryGetFrameFileName(frame);
            var line = DebugHelpers.TryGetFrameLine(frame);
            if (string.IsNullOrEmpty(path) || line < 1) return null;
            var data = new JObject { ["fileName"] = Limit(path), ["line"] = line };
            Read(data, "lines", () =>
            {
                var doc = (TextDocument)dte.Documents.Item(path).Object("TextDocument");
                var point = doc.StartPoint.CreateEditPoint();
                var lines = new JArray();
                for (int n = Math.Max(1, line - 3); n <= Math.Min(doc.EndPoint.Line, line + 3); n++)
                {
                    point.MoveToLineAndOffset(n, 1);
                    var length = Math.Min(512, point.LineLength);
                    lines.Add(new JObject { ["line"] = n, ["text"] = point.GetText(length) });
                }
                return lines;
            });
            return data;
        }
    }
}

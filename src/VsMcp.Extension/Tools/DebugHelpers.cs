using EnvDTE;
using EnvDTE90a;

namespace VsMcp.Extension.Tools
{
    /// <summary>
    /// Shared helper methods for debug-related tools.
    /// </summary>
    internal static class DebugHelpers
    {
        // Localized forms of "Unknown" returned by VS for unrecognized frame languages
        private static readonly System.Collections.Generic.HashSet<string> UnknownLanguageNames =
            new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase)
            { "Unknown", "不明", "未知", "알 수 없음", "Unbekannt", "Inconnu", "Desconocido", "Sconosciuto", "Desconhecido", "Неизвестно", "Bilinmiyor", "Neznámý", "Nieznany" };

        /// <summary>
        /// Determines if a stack frame is likely a managed code frame.
        /// Uses heuristics: known managed languages, or namespace-qualified function names.
        /// </summary>
        public static bool IsManagedFrame(StackFrame frame)
        {
            try
            {
                var lang = frame.Language;
                if (!string.IsNullOrEmpty(lang) && !UnknownLanguageNames.Contains(lang))
                    return true;

                var funcName = frame.FunctionName;
                if (string.IsNullOrEmpty(funcName))
                    return false;

                if (funcName.Length >= 8 && funcName[0] == '0' && funcName[1] == '0')
                    return false;

                if (funcName.StartsWith("["))
                    return false;

                if (funcName.Contains(".") && !funcName.Contains("\\"))
                    return true;
            }
            catch { }
            return false;
        }

        public static StackFrame FindFrameWithLocals(Debugger debugger, out int threadId)
        {
            var current = debugger.CurrentThread;
            threadId = current?.ID ?? 0;
            var selected = debugger.CurrentStackFrame;
            if (HasLocals(selected)) return selected;
            if (current != null)
            {
                foreach (StackFrame frame in current.StackFrames)
                    if (IsManagedFrame(frame) && HasLocals(frame)) return frame;
            }
            foreach (Thread thread in debugger.CurrentProgram.Threads)
            {
                if (thread.ID == threadId) continue;
                try
                {
                    foreach (StackFrame frame in thread.StackFrames)
                    {
                        if (!IsManagedFrame(frame) || !HasLocals(frame)) continue;
                        threadId = thread.ID;
                        return frame;
                    }
                }
                catch (System.Runtime.InteropServices.COMException) { }
            }
            return selected;
        }

        private static bool HasLocals(StackFrame frame)
        {
            try { return frame?.Locals?.Count > 0; }
            catch (System.Runtime.InteropServices.COMException) { return false; }
        }

        public static Expression TryEvaluateExpression(Debugger debugger, string expression, bool useAutoExpandRules = false, int timeout = 3000)
        {
            try
            {
                var result = debugger.GetExpression(expression, useAutoExpandRules, timeout);
                return result?.IsValidValue == true ? result : null;
            }
            catch (System.Runtime.InteropServices.COMException) { return null; }
        }

        public static string TryGetFrameFileName(StackFrame frame)
        {
            try
            {
                if (frame is StackFrame2 frame2)
                    return frame2.FileName ?? "";
            }
            catch { }

            try
            {
                var prop = frame.GetType().GetProperty("FileName");
                if (prop != null) return prop.GetValue(frame)?.ToString() ?? "";
            }
            catch { }

            return "";
        }

        public static int TryGetFrameLine(StackFrame frame)
        {
            try
            {
                if (frame is StackFrame2 frame2)
                    return checked((int)frame2.LineNumber);
            }
            catch { }

            try
            {
                var prop = frame.GetType().GetProperty("LineNumber");
                if (prop != null) return (int)(uint)prop.GetValue(frame);
            }
            catch { }

            return 0;
        }

        public static string TryGetThreadLocation(Thread thread)
        {
            try
            {
                var frames = thread.StackFrames;
                if (frames != null)
                {
                    foreach (StackFrame frame in frames)
                    {
                        return frame.FunctionName;
                    }
                }
            }
            catch { }
            return "";
        }
    }
}

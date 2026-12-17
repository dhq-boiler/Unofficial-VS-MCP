using System;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;

namespace VsMcp.Extension.Services
{
    public static class FocusGuard
    {
        private static int _enabled = 1;
        private static IDebuggerInternal1808 _control;
        private static long _generation;
        private static string _lastRequest = "notAttempted";

        public static bool Enabled => Volatile.Read(ref _enabled) != 0;
        public const string DebugLimit = "Visual Studio or the debuggee may still activate its window, including on a later break.";

        // This optional interface exists on recent VS debugger services. An older service
        // must remain usable without loading or redistributing VS private assemblies.
        [ComImport, Guid("BC819683-59F2-4E25-AE30-CB979BF04083"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IDebuggerInternal1808
        {
            [PreserveSig]
            int SuppressForegroundSwitching(bool suppress);
        }

        public static void SetEnabled(bool enabled)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            Interlocked.Exchange(ref _enabled, enabled ? 1 : 0);
            if (!enabled) Release();
        }

        public static void RunDebugCommand(Action command, bool observing)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _generation++;
            if (Enabled && observing && _control == null)
            {
                try
                {
                    var service = Package.GetGlobalService(typeof(SVsShellDebugger)) as IDebuggerInternal1808;
                    if (service?.SuppressForegroundSwitching(true) == 0) _control = service;
                }
                catch (COMException) { }
            }
            Volatile.Write(ref _lastRequest, !Enabled ? "disabled" : _control == null ? "unavailable" : "requested");
            try { command(); }
            catch
            {
                Release();
                throw;
            }
        }

        public static string LastDebugSuppressionRequest => Volatile.Read(ref _lastRequest);
        public static bool DebugSuppressionRequested => Volatile.Read(ref _control) != null;

        public static void ReleaseAfterBreak()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (_control == null) return;
            var generation = _generation;
            // VS can still process its break UI after the DTE event handler returns.
            System.Windows.Threading.Dispatcher.CurrentDispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.ContextIdle,
                new Action(() => { if (generation == _generation) Release(); }));
        }

        public static void Release()
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            _generation++;
            if (_control == null) return;
            try
            {
                if (_control.SuppressForegroundSwitching(false) >= 0) _control = null;
            }
            catch (COMException) { }
        }
    }
}

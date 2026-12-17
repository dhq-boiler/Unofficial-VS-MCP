using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using VsMcp.Shared;

namespace VsMcp.Extension.Tools;

internal sealed class IsolatedLivePreview : IVsWindowFrameEvents, IDisposable
{
    private static readonly Guid PreviewId = new Guid("db388bf8-d8ab-4d02-9b1c-0ad37b3db1b0");
    private readonly IVsUIShell _shell;
    private uint _cookie;
    private bool _pending;
    private bool _disposed;
    internal static string Status { get; private set; } = "inactive";

    private IsolatedLivePreview(IVsUIShell shell) => _shell = shell;

    internal static IsolatedLivePreview Start()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        try
        {
            if (!ComputerPolicy.ShouldHideLivePreview(UiTools.CurrentDesktop(), Environment.GetCommandLineArgs()))
                return null;
            var shell = Package.GetGlobalService(typeof(SVsUIShell)) as IVsUIShell;
            if (!(shell is IVsUIShell7 events))
            {
                Status = "unavailable";
                return null;
            }
            var guard = new IsolatedLivePreview(shell);
            guard._cookie = events.AdviseWindowFrameEvents(guard);
            Status = "watching";
            guard.HideExisting();
            return guard;
        }
        catch (Exception ex)
        {
            Failed(ex);
            return null;
        }
    }

    private static void Failed(Exception ex)
    {
        Status = "unavailable";
        Debug.WriteLine($"[VsMcp] Live Preview guard: {ex.GetType().Name} (0x{ex.HResult:X8})");
    }

    private void HideExisting()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        _pending = false;
        if (_disposed) return;
        try
        {
            var id = PreviewId;
            // Creating the frame would load XAML diagnostics even for non-XAML solutions.
            if (_shell.FindToolWindow(0, ref id, out var frame) < 0 || frame == null || frame.IsVisible() != 0)
                return;
            Status = frame.Hide() >= 0 && frame.IsVisible() == 1 ? "hidden" : "hideFailed";
        }
        catch (Exception ex) { Failed(ex); }
    }

    public void OnFrameIsVisibleChanged(IVsWindowFrame frame, bool visible)
    {
        if (!visible || _disposed || _pending) return;
        try
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            if (frame.GetGuidProperty((int)__VSFPROPID.VSFPROPID_GuidPersistenceSlot, out var id) < 0 ||
                id != PreviewId) return;
            // Hiding synchronously inside the shell layout callback can re-enter the layout change.
            _pending = true;
            // JTF runs at Background priority, after the Render pass that starts the preview.
            var queue = new DispatcherSynchronizationContext(Dispatcher.CurrentDispatcher, DispatcherPriority.Normal);
            queue.Post(_ => HideExisting(), null);
        }
        catch (Exception ex) { _pending = false; Failed(ex); }
    }

    public void Dispose()
    {
        ThreadHelper.ThrowIfNotOnUIThread();
        if (_disposed) return;
        _disposed = true;
        try { ((IVsUIShell7)_shell).UnadviseWindowFrameEvents(_cookie); }
        catch (COMException ex) { Failed(ex); }
    }

    public void OnFrameCreated(IVsWindowFrame frame) { }
    public void OnFrameDestroyed(IVsWindowFrame frame) { }
    public void OnFrameIsOnScreenChanged(IVsWindowFrame frame, bool onScreen) { }
    public void OnActiveFrameChanged(IVsWindowFrame oldFrame, IVsWindowFrame newFrame) { }
}

using System;
using System.Runtime.InteropServices;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.TextManager.Interop;

namespace Microsoft.VisualStudio
{
    internal static class ErrorHandler
    {
        internal static void ThrowOnFailure(int hresult) => Marshal.ThrowExceptionForHR(hresult);
    }
}

namespace Microsoft.VisualStudio.ComponentModelHost
{
    internal sealed class SComponentModel { }
    internal interface IComponentModel { T GetService<T>() where T : class; }
}

namespace Microsoft.VisualStudio.Editor
{
    internal interface IVsEditorAdaptersFactoryService { ITextBuffer GetDocumentBuffer(IVsTextBuffer adapter); }
}

namespace Microsoft.VisualStudio.Shell
{
    internal static class ThreadHelper
    {
        internal static void ThrowIfNotOnUIThread() { }
    }

    internal static class ServiceProvider
    {
        internal static readonly object GlobalProvider = new object();
    }

    internal sealed class RunningDocumentTable
    {
        internal RunningDocumentTable(object serviceProvider) { }
        internal static object Document { get; set; }
        internal static uint Cookie { get; set; }

        internal object FindDocument(string path, out uint cookie)
        {
            cookie = Cookie;
            return Document;
        }
    }

    internal static class Package
    {
        internal static object GetGlobalService(Type serviceType) => new ComponentModel();

        private sealed class ComponentModel : IComponentModel, IVsEditorAdaptersFactoryService
        {
            public T GetService<T>() where T : class => (T)(object)this;
            public ITextBuffer GetDocumentBuffer(IVsTextBuffer adapter) => adapter as ITextBuffer;
        }
    }
}

namespace Microsoft.VisualStudio.Shell.Interop
{
    internal enum VSSAVEFLAGS { VSSAVE_SilentSave }

    internal interface IVsPersistDocData
    {
        int IsDocDataDirty(out int dirty);
        int SaveDocData(VSSAVEFLAGS flags, out string newMoniker, out int cancelled);
    }
}

namespace Microsoft.VisualStudio.Text
{
    internal struct EditOptions
    {
        internal static EditOptions DefaultMinimalChange => default;
    }

    internal interface ITextSnapshot
    {
        int Length { get; }
        string GetText();
    }

    internal interface ITextBuffer
    {
        ITextSnapshot CurrentSnapshot { get; }
        ITextEdit CreateEdit(EditOptions options, int? reiteratedVersionNumber, object editTag);
    }

    internal interface ITextEdit : IDisposable
    {
        bool Canceled { get; }
        bool Replace(int start, int length, string text);
        ITextSnapshot Apply();
    }
}

namespace Microsoft.VisualStudio.TextManager.Interop
{
    internal interface IVsTextBuffer { }
    internal interface IVsTextBufferProvider { int GetTextBuffer(out IVsTextBuffer buffer); }
}

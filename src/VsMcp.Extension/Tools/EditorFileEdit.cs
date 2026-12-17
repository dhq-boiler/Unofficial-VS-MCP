using System;
using System.IO;
using Microsoft.VisualStudio;
using Microsoft.VisualStudio.ComponentModelHost;
using Microsoft.VisualStudio.Editor;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.TextManager.Interop;

namespace VsMcp.Extension.Tools
{
    internal sealed class EditorFileEdit
    {
        private readonly DiskEditVersion disk;
        private readonly ITextSnapshot snapshot;

        private EditorFileEdit(DiskEditVersion disk, ITextSnapshot snapshot)
        {
            this.disk = disk;
            this.snapshot = snapshot;
        }

        public string Original => snapshot?.GetText() ?? disk.ReadText();

        private static ITextBuffer FindBuffer(string path, out IVsPersistDocData persistence)
        {
            ThreadHelper.ThrowIfNotOnUIThread();
            var data = new RunningDocumentTable(ServiceProvider.GlobalProvider).FindDocument(path, out var cookie);
            if (data == null && cookie != 0)
                throw new IOException("The open document buffer is unavailable: " + path);
            persistence = data as IVsPersistDocData;
            if (data == null) return null;
            var adapter = data as IVsTextBuffer;
            if (adapter == null && data is IVsTextBufferProvider provider)
            {
                ErrorHandler.ThrowOnFailure(provider.GetTextBuffer(out var lines));
                adapter = lines;
            }
            var components = (IComponentModel)Package.GetGlobalService(typeof(SComponentModel));
            var buffer = adapter == null ? null : components.GetService<IVsEditorAdaptersFactoryService>().GetDocumentBuffer(adapter);
            return buffer ?? throw new IOException("Cannot access the open document's text buffer: " + path);
        }

        public static ITextSnapshot CaptureSnapshot(string path)
        {
            return FindBuffer(path, out _)?.CurrentSnapshot;
        }

        private static void RequireClean(IVsPersistDocData persistence)
        {
            if (persistence == null)
                throw new IOException("Cannot verify the open document's saved state.");
            ErrorHandler.ThrowOnFailure(persistence.IsDocDataDirty(out var dirty));
            if (dirty != 0)
                throw new IOException("Edit conflict: the open document has unsaved changes.");
        }

        public static EditorFileEdit Capture(string path, bool allowNew)
        {
            var buffer = FindBuffer(path, out var persistence);
            var disk = DiskEditVersion.Capture(path);
            if (buffer != null)
            {
                RequireClean(persistence);
                if (!disk.Exists || buffer.CurrentSnapshot.GetText() != disk.ReadText())
                    throw new IOException("Edit conflict: the editor and disk contents differ.");
            }
            if (!allowNew && !disk.Exists) throw new FileNotFoundException("File not found: " + path);
            return new EditorFileEdit(disk, buffer?.CurrentSnapshot);
        }

        public void Apply(string path, string content)
        {
            var buffer = FindBuffer(path, out var persistence);
            if (snapshot != null && snapshot != buffer?.CurrentSnapshot)
                throw new IOException("Edit conflict: the original editor snapshot has changed.");
            if (buffer == null)
            {
                disk.Write(path, content);
                return;
            }
            RequireClean(persistence);
            disk.Verify(DiskEditVersion.Capture(path));
            var current = buffer.CurrentSnapshot;
            if (current.GetText() != Original)
                throw new IOException("Edit conflict: the editor contents have changed.");
            if (current.GetText() == content) return;
            using (var edit = buffer.CreateEdit(EditOptions.DefaultMinimalChange, null, null))
            {
                if (!edit.Replace(0, current.Length, content))
                    throw new IOException("The editor refused the change.");
                edit.Apply();
                if (edit.Canceled || buffer.CurrentSnapshot.GetText() != content)
                    throw new IOException("The editor did not apply the proposed text.");
            }
            int cancelled;
            try
            {
                ErrorHandler.ThrowOnFailure(persistence.SaveDocData(VSSAVEFLAGS.VSSAVE_SilentSave, out _, out cancelled));
            }
            catch (Exception error)
            {
                throw new IOException($"The edit was applied to the editor buffer, but saving '{path}' failed. Do not retry the edit. Inspect the buffer and the file on disk before saving.", error);
            }
            if (cancelled != 0)
                throw new IOException($"The edit was applied to the editor buffer, but saving '{path}' was cancelled. Do not retry the edit. Inspect the buffer and the file on disk before saving.");
        }
    }
}

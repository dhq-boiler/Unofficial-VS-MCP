using System;
using System.IO;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Microsoft.VisualStudio.Text;
using Microsoft.VisualStudio.TextManager.Interop;
using VsMcp.Extension.Tools;

internal static class EditorFileEditChecks
{
    internal static void Run(string root, Action<string, Action> check, Action<bool, string> require,
        Action<Action, string> throwsConflict)
    {
        var path = Path.Combine(root, "editor.txt");

        check("Reading an open document returns unsaved text and preparing an edit refuses it", () =>
        {
            var document = OpenDocument("unsaved");
            document.IsDirty = true;

            require(EditorFileEdit.CaptureSnapshot(path).GetText() == "unsaved", "The read should see the current working text.");
            throwsConflict(() => EditorFileEdit.Capture(path, allowNew: false), "unsaved changes");
            RequirePreserved(document, "unsaved");
        });

        check("Approval refuses an edit if the original snapshot changed even if the text matches again", () =>
        {
            var document = OpenDocument("original");
            var proposed = EditorFileEdit.Capture(path, allowNew: false);
            document.ChangeText("edited");
            document.ChangeText("original");

            throwsConflict(() => proposed.Apply(path, "requested"), "editor snapshot has changed");
            RequirePreserved(document, "original");
        });

        check("Approval refuses unsaved work in a document opened after the proposal", () =>
        {
            File.WriteAllText(path, "original");
            RunningDocumentTable.Document = null;
            RunningDocumentTable.Cookie = 0;
            var proposed = EditorFileEdit.Capture(path, allowNew: false);
            var document = OpenDocument("unsaved");
            document.IsDirty = true;

            throwsConflict(() => proposed.Apply(path, "requested"), "unsaved changes");
            RequirePreserved(document, "unsaved");
        });

        check("A clean editor with different disk content conflicts at capture", () =>
        {
            var document = OpenDocument("previous version");

            throwsConflict(() => EditorFileEdit.Capture(path, allowNew: false), "editor and disk contents differ");
            RequirePreserved(document, "previous version");
        });

        check("Approval detects a disk edit even if the clean editor snapshot did not change", () =>
        {
            var document = OpenDocument("original");
            var proposed = EditorFileEdit.Capture(path, allowNew: false);
            File.WriteAllText(path, "external");

            throwsConflict(() => proposed.Apply(path, "requested"), "file changed");
            RequirePreserved(document, "original", expectedDisk: "external");
        });

        check("A tracked document with unavailable data never falls back to a disk edit", () =>
        {
            File.WriteAllText(path, "original");
            RunningDocumentTable.Document = null;
            RunningDocumentTable.Cookie = 1;

            throwsConflict(() => EditorFileEdit.Capture(path, allowNew: false), "open document buffer is unavailable");
            require(File.ReadAllText(path) == "original", "The tracked file should not be overwritten.");
        });

        check("A clean unchanged document is edited and saved through its existing buffer", () =>
        {
            var document = OpenDocument("original");
            var proposed = EditorFileEdit.Capture(path, allowNew: false);

            proposed.Apply(path, "requested");
            require(document.EditCount == 1 && document.SaveCount == 1, "The editor should apply and save once.");
            require(document.CurrentSnapshot.GetText() == "requested", "The existing buffer should contain the edited text.");
            require(File.ReadAllText(path) == "requested", "The fake editor should save the edited text.");
        });

        check("Save cancellation and failure identify the edit already made in the buffer", () =>
        {
            foreach (bool cancel in new[] { true, false })
            {
                var document = OpenDocument("original");
                document.CancelSave = cancel;
                document.SaveResult = cancel ? 0 : unchecked((int)0x80004005);
                var proposed = EditorFileEdit.Capture(path, allowNew: false);

                throwsConflict(() => proposed.Apply(path, "requested"), "Do not retry the edit.");
                require(document.EditCount == 1 && document.SaveCount == 1, "The failed operation must not retry the edit or save.");
                require(document.CurrentSnapshot.GetText() == "requested" && document.IsDirty,
                    "The buffer should retain the edit as unsaved work.");
                require(File.ReadAllText(path) == "original", "The failed save should leave the original disk contents in this scenario.");
            }
        });

        DocumentDouble OpenDocument(string text)
        {
            File.WriteAllText(path, "original");
            var document = new DocumentDouble(path, text);
            RunningDocumentTable.Document = document;
            RunningDocumentTable.Cookie = 1;
            return document;
        }

        void RequirePreserved(DocumentDouble document, string text, string expectedDisk = "original")
        {
            require(document.CurrentSnapshot.GetText() == text, "The conflict should preserve editor text.");
            require(document.EditCount == 0 && document.SaveCount == 0, "The conflict should neither edit nor save the document.");
            require(File.ReadAllText(path) == expectedDisk, "The conflict should preserve disk text.");
        }
    }

    private sealed class DocumentDouble : IVsTextBuffer, IVsPersistDocData, ITextBuffer
    {
        private readonly string path;

        internal DocumentDouble(string path, string text)
        {
            this.path = path;
            ChangeText(text);
        }

        public ITextSnapshot CurrentSnapshot { get; private set; }
        internal bool IsDirty { get; set; }
        internal bool CancelSave { get; set; }
        internal int SaveResult { get; set; }
        internal int EditCount { get; private set; }
        internal int SaveCount { get; private set; }
        internal void ChangeText(string text) => CurrentSnapshot = new Snapshot(text);

        public int IsDocDataDirty(out int dirty)
        {
            dirty = IsDirty ? 1 : 0;
            return 0;
        }

        public int SaveDocData(VSSAVEFLAGS flags, out string newMoniker, out int cancelled)
        {
            SaveCount++;
            newMoniker = path;
            cancelled = CancelSave ? 1 : 0;
            if (!CancelSave && SaveResult >= 0)
            {
                File.WriteAllText(path, CurrentSnapshot.GetText());
                IsDirty = false;
            }
            return SaveResult;
        }

        public ITextEdit CreateEdit(EditOptions options, int? reiteratedVersionNumber, object editTag)
        {
            EditCount++;
            return new Edit(this);
        }

        private sealed class Snapshot : ITextSnapshot
        {
            private readonly string text;

            internal Snapshot(string text) => this.text = text;
            public int Length => text.Length;
            public string GetText() => text;
        }

        private sealed class Edit : ITextEdit
        {
            private readonly DocumentDouble owner;
            private string replacement;

            internal Edit(DocumentDouble owner) => this.owner = owner;
            public bool Canceled => false;

            public bool Replace(int start, int length, string text)
            {
                replacement = owner.CurrentSnapshot.GetText().Remove(start, length).Insert(start, text);
                return true;
            }

            public ITextSnapshot Apply()
            {
                owner.ChangeText(replacement);
                owner.IsDirty = true;
                return owner.CurrentSnapshot;
            }

            public void Dispose() { }
        }
    }
}

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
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
    public static class EditorTools
    {
        public static void Register(McpToolRegistry registry, VsServiceAccessor accessor)
        {
            registry.Register(
                new McpToolDefinition(
                    "file_open",
                    "Open a file in the Visual Studio editor",
                    SchemaBuilder.Create()
                        .AddString("path", "Full path to the file to open", required: true)
                        .AddInteger("line", "Optional line number to navigate to")
                        .Build()),
                args => FileOpenAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "file_close",
                    "Close a file in the editor. If no path is specified, closes the active document.",
                    SchemaBuilder.Create()
                        .AddString("path", "Path to the file to close (optional, closes active document if omitted)")
                        .AddBoolean("save", "Save before closing (default: true)")
                        .Build()),
                args => FileCloseAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "file_read",
                    "Read a file by path, including unsaved text in its open editor buffer. Can optionally read specific line ranges. For information about the document currently focused in the VS editor (without specifying a path), use get_active_document.",
                    SchemaBuilder.Create()
                        .AddString("path", "Full path to the file to read", required: true)
                        .AddInteger("startLine", "Start line number (1-based, optional)")
                        .AddInteger("endLine", "End line number (1-based, optional)")
                        .Build()),
                args => FileReadAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "file_write",
                    "DESTRUCTIVE: overwrite a file's entire contents (no diff, no approval). Refuses unsaved or conflicting changes and updates an open editor in place. For partial replacement use file_edit; to show the user a diff preview that requires explicit approval before applying, use edit_preview with the 'content' parameter.",
                    SchemaBuilder.Create()
                        .AddString("path", "Full path to the file to write", required: true)
                        .AddString("content", "The content to write to the file", required: true)
                        .Build()),
                args => FileWriteAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "file_edit",
                    "Replace a unique text occurrence. Refuses unsaved or conflicting changes and updates an open editor in place.",
                    SchemaBuilder.Create()
                        .AddString("path", "Full path to the file to edit", required: true)
                        .AddString("oldText", "The exact text to find and replace", required: true)
                        .AddString("newText", "The replacement text", required: true)
                        .Build()),
                args => FileEditAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "get_active_document",
                    "Get information about the document currently focused in the VS editor (path, language, dirty state, caret position). Use this to answer 'what file is the user looking at right now'. To read the contents of a specific file by path, use file_read.",
                    SchemaBuilder.Empty()),
                args => GetActiveDocumentAsync(accessor));

            registry.Register(
                new McpToolDefinition(
                    "find_in_files",
                    "Text search across the solution directory, project directories, and linked project files (literal text or regex). Searches the file system directly (fast, does not block VS UI). Skips bin/obj/.vs/packages/node_modules. Not symbol-aware — for finding references of a symbol use code_find_references; for navigating to a definition use code_goto_definition.",
                    SchemaBuilder.Create()
                        .AddString("query", "The search text or pattern", required: true)
                        .AddString("filePattern", "File patterns separated by semicolons (e.g. '*.cs;*.xaml'); default: '*.*'")
                        .AddBoolean("matchCase", "Whether to match case (default: false)")
                        .AddBoolean("useRegex", "Whether to use regular expressions (default: false)")
                        .AddInteger("maxResults", "Maximum number of results to return (default: 100)")
                        .Build()),
                args => FindInFilesAsync(accessor, args));
        }

        private static async Task<McpToolResult> FileOpenAsync(VsServiceAccessor accessor, JObject args)
        {
            var path = args.Value<string>("path");
            if (string.IsNullOrEmpty(path))
                return McpToolResult.Error("Parameter 'path' is required");

            var line = args.Value<int?>("line");

            return await accessor.RunOnUIThreadAsync(() =>
            {
                var dte = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory
                    .Run(() => accessor.GetDteAsync());

                dte.ItemOperations.OpenFile(path, Constants.vsViewKindTextView);

                if (line.HasValue && line.Value > 0 && dte.ActiveDocument != null)
                {
                    var selection = (TextSelection)dte.ActiveDocument.Selection;
                    selection.GotoLine(line.Value, false);
                }

                return McpToolResult.Success($"Opened file: {path}");
            });
        }

        private static async Task<McpToolResult> FileCloseAsync(VsServiceAccessor accessor, JObject args)
        {
            var path = args.Value<string>("path");
            var save = args.Value<bool?>("save") ?? true;

            return await accessor.RunOnUIThreadAsync(() =>
            {
                var dte = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory
                    .Run(() => accessor.GetDteAsync());

                if (!string.IsNullOrEmpty(path))
                {
                    foreach (Document doc in dte.Documents)
                    {
                        if (string.Equals(doc.FullName, path, StringComparison.OrdinalIgnoreCase))
                        {
                            doc.Close(save ? vsSaveChanges.vsSaveChangesYes : vsSaveChanges.vsSaveChangesNo);
                            return McpToolResult.Success($"Closed file: {path}");
                        }
                    }
                    return McpToolResult.Error($"File not open: {path}");
                }
                else
                {
                    if (dte.ActiveDocument == null)
                        return McpToolResult.Error("No active document");

                    var name = dte.ActiveDocument.FullName;
                    dte.ActiveDocument.Close(save ? vsSaveChanges.vsSaveChangesYes : vsSaveChanges.vsSaveChangesNo);
                    return McpToolResult.Success($"Closed active document: {name}");
                }
            });
        }

        private static async Task<McpToolResult> FileReadAsync(VsServiceAccessor accessor, JObject args)
        {
            var path = args.Value<string>("path");
            if (string.IsNullOrEmpty(path))
                return McpToolResult.Error("Parameter 'path' is required");

            var startLine = args.Value<int?>("startLine");
            var endLine = args.Value<int?>("endLine");

            path = Path.GetFullPath(path);
            var snapshot = await accessor.RunOnUIThreadAsync(() => EditorFileEdit.CaptureSnapshot(path));
            return await Task.Run(() => ReadLines(path, snapshot?.GetText(), startLine, endLine));
        }

        private static McpToolResult ReadLines(string path, string bufferText, int? startLine, int? endLine)
        {
            if (bufferText == null && !File.Exists(path))
                return McpToolResult.Error($"File not found: {path}");

            int start = startLine > 0 ? startLine.Value - 1 : 0;
            int limit = endLine > 0 ? endLine.Value : int.MaxValue;
            var sb = new StringBuilder();
            int totalLines = 0;
            using (TextReader reader = bufferText == null ? (TextReader)File.OpenText(path) : new StringReader(bufferText))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (totalLines >= start && totalLines < limit) sb.AppendLine(line);
                    totalLines++;
                }
            }
            int end = Math.Min(limit, totalLines);

            if (start >= totalLines && (totalLines > 0 || startLine.HasValue))
                return McpToolResult.Error($"Start line {startLine} exceeds file length ({totalLines} lines)");

            return McpToolResult.Success(new
            {
                path,
                totalLines,
                startLine = start + 1,
                endLine = end,
                content = sb.ToString()
            });
        }

        private static async Task<McpToolResult> FileWriteAsync(VsServiceAccessor accessor, JObject args)
        {
            var path = args.Value<string>("path");
            if (string.IsNullOrEmpty(path))
                return McpToolResult.Error("Parameter 'path' is required");

            var content = args.Value<string>("content");
            if (content == null)
                return McpToolResult.Error("Parameter 'content' is required");

            return await ApplyFileEditAsync(accessor, path, content, null);
        }

        private static async Task<McpToolResult> FileEditAsync(VsServiceAccessor accessor, JObject args)
        {
            var path = args.Value<string>("path");
            if (string.IsNullOrEmpty(path))
                return McpToolResult.Error("Parameter 'path' is required");

            var oldText = args.Value<string>("oldText");
            if (string.IsNullOrEmpty(oldText))
                return McpToolResult.Error("Parameter 'oldText' is required");

            var newText = args.Value<string>("newText") ?? "";

            return await ApplyFileEditAsync(accessor, path, newText, oldText);
        }

        private static Task<McpToolResult> ApplyFileEditAsync(VsServiceAccessor accessor, string path, string replacement, string oldText)
        {
            return accessor.RunOnUIThreadAsync(() =>
            {
                try
                {
                    path = Path.GetFullPath(path);
                    var original = EditorFileEdit.Capture(path, allowNew: oldText == null);
                    var content = oldText == null ? replacement : DiskEditVersion.ReplaceUnique(original.Original, oldText, replacement);
                    original.Apply(path, content);
                    return McpToolResult.Success(oldText == null ? $"File written: {path}" : $"File edited: {path}");
                }
                catch (Exception ex)
                {
                    return McpToolResult.Error(ex.Message);
                }
            });
        }

        private static async Task<McpToolResult> GetActiveDocumentAsync(VsServiceAccessor accessor)
        {
            return await accessor.RunOnUIThreadAsync(() =>
            {
                var dte = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory
                    .Run(() => accessor.GetDteAsync());

                if (dte.ActiveDocument == null)
                    return McpToolResult.Error("No active document");

                var doc = dte.ActiveDocument;
                var cursorLine = 0;
                var cursorColumn = 0;

                try
                {
                    var selection = (TextSelection)doc.Selection;
                    cursorLine = selection.ActivePoint.Line;
                    cursorColumn = selection.ActivePoint.DisplayColumn;
                }
                catch { }

                var lineCount = 0;
                try
                {
                    var textDoc = (TextDocument)doc.Object("TextDocument");
                    lineCount = textDoc.EndPoint.Line;
                }
                catch { }

                return McpToolResult.Success(new
                {
                    path = doc.FullName,
                    name = doc.Name,
                    language = doc.Language,
                    saved = doc.Saved,
                    readOnly = doc.ReadOnly,
                    cursorLine,
                    cursorColumn,
                    lineCount
                });
            });
        }

        private static async Task<McpToolResult> FindInFilesAsync(VsServiceAccessor accessor, JObject args)
        {
            var query = args.Value<string>("query");
            if (string.IsNullOrEmpty(query))
                return McpToolResult.Error("Parameter 'query' is required");

            var filePattern = args.Value<string>("filePattern") ?? "*.*";
            var matchCase = args.Value<bool?>("matchCase") ?? false;
            var useRegex = args.Value<bool?>("useRegex") ?? false;
            var maxResults = args.Value<int?>("maxResults") ?? 100;

            string solutionDir = null;
            var searchDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var projectFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await accessor.RunOnUIThreadAsync(() =>
            {
                var dte = Microsoft.VisualStudio.Shell.ThreadHelper.JoinableTaskFactory
                    .Run(() => accessor.GetDteAsync());

                if (dte.Solution != null && !string.IsNullOrEmpty(dte.Solution.FullName))
                {
                    solutionDir = Path.GetDirectoryName(dte.Solution.FullName);
                    searchDirectories.Add(solutionDir);
                    foreach (Project project in dte.Solution.Projects)
                        CollectSearchPaths(project, searchDirectories, projectFiles);
                }
            });

            if (string.IsNullOrEmpty(solutionDir))
                return McpToolResult.Error("No solution is open");

            // Search files on a background thread (not the UI thread)
            try
            {
                return await Task.Run(Search);
            }
            catch (RegexMatchTimeoutException)
            {
                return McpToolResult.Error("Regex match timed out");
            }

            McpToolResult Search()
            {
                var comparison = matchCase ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase;
                var results = new List<object>();
                var filesSearched = 0;

                Regex regex = null;
                if (useRegex)
                {
                    var options = matchCase ? RegexOptions.None : RegexOptions.IgnoreCase;
                    try
                    {
                        regex = SearchRegex.Create(query, options);
                    }
                    catch (ArgumentException ex)
                    {
                        return McpToolResult.Error("Invalid regex pattern: " + ex.Message);
                    }
                }

                foreach (var file in SearchFileEnumerator.Enumerate(searchDirectories, projectFiles, filePattern))
                {
                    filesSearched++;

                    try
                    {
                        var lines = File.ReadAllLines(file);
                        for (int i = 0; i < lines.Length; i++)
                        {
                            bool match = useRegex
                                ? regex.IsMatch(lines[i])
                                : lines[i].IndexOf(query, comparison) >= 0;

                            if (match)
                            {
                                results.Add(new
                                {
                                    file = file.StartsWith(solutionDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)
                                        ? file.Substring(solutionDir.TrimEnd(Path.DirectorySeparatorChar).Length + 1)
                                        : file,
                                    line = i + 1,
                                    text = lines[i].Trim()
                                });

                                if (results.Count >= maxResults)
                                    break;
                            }
                        }
                    }
                    catch (Exception ex) when (!(ex is RegexMatchTimeoutException)) { /* skip unreadable files */ }

                    if (results.Count >= maxResults)
                        break;
                }

                return McpToolResult.Success(new
                {
                    query,
                    filePattern,
                    filesSearched,
                    matchCount = results.Count,
                    truncated = results.Count >= maxResults,
                    results
                });
            }
        }

        private static void CollectSearchPaths(Project project, ISet<string> directories, ISet<string> files)
        {
            try
            {
                if (project.Kind != "{66A26720-8FB5-11D2-AA7E-00C04F688DDE}" &&
                    !string.IsNullOrEmpty(project.FullName))
                    directories.Add(Path.GetDirectoryName(project.FullName));
                CollectSearchPaths(project.ProjectItems, directories, files);
            }
            catch (System.Runtime.InteropServices.COMException) { }
        }

        private static void CollectSearchPaths(ProjectItems items, ISet<string> directories, ISet<string> files)
        {
            if (items == null)
                return;

            foreach (ProjectItem item in items)
            {
                try
                {
                    if (item.SubProject != null)
                        CollectSearchPaths(item.SubProject, directories, files);
                    for (short index = 1; index <= item.FileCount; index++)
                    {
                        var path = item.FileNames[index];
                        if (File.Exists(path))
                            files.Add(path);
                    }
                    CollectSearchPaths(item.ProjectItems, directories, files);
                }
                catch (System.Runtime.InteropServices.COMException) { }
            }
        }
    }
}

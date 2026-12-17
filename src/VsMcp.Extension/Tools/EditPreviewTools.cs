using System;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Task = System.Threading.Tasks.Task;
using Microsoft.VisualStudio.Imaging;
using Microsoft.VisualStudio.Shell;
using Microsoft.VisualStudio.Shell.Interop;
using Newtonsoft.Json.Linq;
using VsMcp.Extension.McpServer;
using VsMcp.Extension.Services;
using VsMcp.Shared;
using VsMcp.Shared.Protocol;

namespace VsMcp.Extension.Tools
{
    public static class EditPreviewTools
    {
        private static readonly TimeSpan ExpirationTimeout = TimeSpan.FromMinutes(5);

        private static readonly ConcurrentDictionary<string, PendingEdit> _pendingEdits
            = new ConcurrentDictionary<string, PendingEdit>();

        private enum EditStatus
        {
            Pending = 0,
            Approved = 1,
            Rejected = 2,
            Expired = 3,
            Applying,
            Failed
        }

        private class PendingEdit
        {
            public string Id { get; set; }
            public string FilePath { get; set; }
            public EditorFileEdit Original { get; set; }
            public string NewContent { get; set; }
            public string DiffSummary { get; set; }
            public int Status; // EditStatus as int for Interlocked
            public IVsWindowFrame DiffWindowFrame { get; set; }
            public string TempFilePath { get; set; }
            public IVsInfoBarUIElement InfoBarElement { get; set; }
            public uint InfoBarCookie { get; set; }
            public DateTime CreatedAt { get; set; }
        }

        public static void Register(McpToolRegistry registry, VsServiceAccessor accessor)
        {
            registry.Register(
                new McpToolDefinition(
                    "edit_preview",
                    "Show a diff preview of proposed changes in VS and create a pending edit for approval. Requires a clean original document. " +
                    "Use oldText+newText for partial replacement (like file_edit), or content for full replacement (like file_write).",
                    SchemaBuilder.Create()
                        .AddString("path", "Full path to the file to edit", required: true)
                        .AddString("oldText", "The exact text to find and replace (partial replacement mode)")
                        .AddString("newText", "The replacement text (partial replacement mode)")
                        .AddString("content", "The full new content for the file (full replacement mode)")
                        .Build()),
                args => EditPreviewAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "edit_approve",
                    "Approve a pending edit if the original file and editor version still match the preview",
                    SchemaBuilder.Create()
                        .AddString("pendingId", "The pending edit ID to approve", required: true)
                        .Build()),
                args => EditApproveAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "edit_reject",
                    "Reject a pending edit and discard the changes",
                    SchemaBuilder.Create()
                        .AddString("pendingId", "The pending edit ID to reject", required: true)
                        .Build()),
                args => EditRejectAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "edit_list_pending",
                    "List all pending edit previews with their status",
                    SchemaBuilder.Empty()),
                args => EditListPendingAsync());
        }

        private static async Task<McpToolResult> EditPreviewAsync(VsServiceAccessor accessor, JObject args)
        {
            // Clean up expired edits
            CleanUpExpiredEdits(accessor);

            var path = args.Value<string>("path");
            if (string.IsNullOrEmpty(path))
                return McpToolResult.Error("Parameter 'path' is required");

            var content = args.Value<string>("content");
            var oldText = args.Value<string>("oldText");
            var newText = args.Value<string>("newText");

            bool isFullReplace = content != null;
            bool isPartialReplace = oldText != null;

            if (!isFullReplace && !isPartialReplace)
                return McpToolResult.Error("Either 'content' (full replacement) or 'oldText'+'newText' (partial replacement) is required");

            if (isFullReplace && isPartialReplace)
                return McpToolResult.Error("Cannot specify both 'content' and 'oldText'. Use one mode only.");

            path = Path.GetFullPath(path);
            EditorFileEdit original;
            string originalContent;
            string newFileContent;
            try
            {
                original = await accessor.RunOnUIThreadAsync(() => EditorFileEdit.Capture(path, isFullReplace));
                originalContent = original.Original;
                newFileContent = isFullReplace ? content : DiskEditVersion.ReplaceUnique(originalContent, oldText, newText ?? "");
            }
            catch (Exception ex)
            {
                return McpToolResult.Error(ex.Message);
            }

            // Generate diff summary
            var originalLines = originalContent.Split('\n').Length;
            var newLines = newFileContent.Split('\n').Length;
            var diffSummary = $"Lines: {originalLines} → {newLines} ({(newLines >= originalLines ? "+" : "")}{newLines - originalLines})";

            // Create pending edit
            var pendingId = Guid.NewGuid().ToString("N").Substring(0, 8);
            var pending = new PendingEdit
            {
                Id = pendingId,
                FilePath = path,
                Original = original,
                NewContent = newFileContent,
                DiffSummary = diffSummary,
                Status = (int)EditStatus.Pending,
                CreatedAt = DateTime.UtcNow
            };

            // Write temp file and show diff on UI thread
            try
            {
                var tempDir = Path.Combine(Path.GetTempPath(), "VsMcp", "preview");
                Directory.CreateDirectory(tempDir);
                var fileName = Path.GetFileName(path);
                var tempFile = Path.Combine(tempDir, $"{pendingId}_{fileName}");
                File.WriteAllText(tempFile, newFileContent, Encoding.UTF8);
                pending.TempFilePath = tempFile;

                var leftFile = Path.Combine(tempDir, $"{pendingId}_original_{fileName}");
                File.WriteAllText(leftFile, originalContent, Encoding.UTF8);

                await accessor.RunOnUIThreadAsync(() =>
                {
                    var diffService = (IVsDifferenceService)Package.GetGlobalService(typeof(SVsDifferenceService));
                    if (diffService == null)
                    {
                        throw new InvalidOperationException("IVsDifferenceService not available");
                    }

                    var frame = diffService.OpenComparisonWindow2(
                        leftFile,
                        tempFile,
                        $"Review Edit: {fileName} [{pendingId}]",
                        null,
                        "Current",
                        "Proposed",
                        null,
                        null,
                        0);

                    if (frame == null) throw new InvalidOperationException("Cannot open comparison window.");
                    Microsoft.VisualStudio.ErrorHandler.ThrowOnFailure(frame.Show());
                    pending.DiffWindowFrame = frame;
                    _pendingEdits[pendingId] = pending;

                    // Add InfoBar
                    try
                    {
                        object hostObj;
                        frame.GetProperty((int)__VSFPROPID7.VSFPROPID_InfoBarHost, out hostObj);
                        var infoBarHost = hostObj as IVsInfoBarHost;
                        if (infoBarHost != null)
                        {
                            var textSpans = new IVsInfoBarTextSpan[]
                            {
                                new InfoBarTextSpan("AI proposed edit — review the diff and choose: ")
                            };
                            var actionItems = new IVsInfoBarActionItem[]
                            {
                                new InfoBarButton("Approve"),
                                new InfoBarButton("Reject")
                            };
                            var model = new InfoBarModel(textSpans, actionItems, KnownMonikers.StatusInformation, isCloseButtonVisible: true);

                            var factory = (IVsInfoBarUIFactory)Package.GetGlobalService(typeof(SVsInfoBarUIFactory));
                            if (factory != null)
                            {
                                var uiElement = factory.CreateInfoBar(model);
                                if (uiElement != null)
                                {
                                    var handler = new InfoBarEventHandler(pending, accessor);
                                    uiElement.Advise(handler, out var cookie);
                                    pending.InfoBarElement = uiElement;
                                    pending.InfoBarCookie = cookie;
                                    infoBarHost.AddInfoBar(uiElement);
                                }
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        System.Diagnostics.Debug.WriteLine($"[VsMcp] InfoBar setup failed: {ex.Message}");
                    }
                });
            }
            catch (Exception ex)
            {
                await CleanUpAsync(accessor, pending);
                return McpToolResult.Error($"Failed to show diff preview: {ex.Message}");
            }

            return McpToolResult.Success(new
            {
                pendingId,
                filePath = path,
                mode = isFullReplace ? "full_replacement" : "partial_replacement",
                diffSummary,
                status = "Pending",
                message = "Diff preview shown in VS. Approve via VS InfoBar or edit_approve tool."
            });
        }

        private static async Task<McpToolResult> EditApproveAsync(VsServiceAccessor accessor, JObject args)
        {
            var pendingId = args.Value<string>("pendingId");
            if (string.IsNullOrEmpty(pendingId))
                return McpToolResult.Error("Parameter 'pendingId' is required");

            if (!_pendingEdits.TryGetValue(pendingId, out var pending))
                return McpToolResult.Error($"Pending edit '{pendingId}' not found");

            return await ApproveAsync(accessor, pending);
        }

        private static async Task<McpToolResult> ApproveAsync(VsServiceAccessor accessor, PendingEdit pending)
        {
            var pendingId = pending.Id;
            var prev = Interlocked.CompareExchange(ref pending.Status, (int)EditStatus.Applying, (int)EditStatus.Pending);
            if (prev != (int)EditStatus.Pending)
            {
                var currentStatus = (EditStatus)pending.Status;
                return McpToolResult.Error($"Pending edit '{pendingId}' is already {currentStatus}");
            }

            try
            {
                await accessor.RunOnUIThreadAsync(() => pending.Original.Apply(pending.FilePath, pending.NewContent));
                Volatile.Write(ref pending.Status, (int)EditStatus.Approved);
            }
            catch (Exception ex)
            {
                Volatile.Write(ref pending.Status, (int)EditStatus.Failed);
                return McpToolResult.Error($"Failed to apply edit: {ex.Message}");
            }
            finally
            {
                await CleanUpAsync(accessor, pending);
            }

            return McpToolResult.Success(new
            {
                pendingId,
                filePath = pending.FilePath,
                status = "Approved",
                message = "Edit applied successfully."
            });
        }

        private static async Task<McpToolResult> EditRejectAsync(VsServiceAccessor accessor, JObject args)
        {
            var pendingId = args.Value<string>("pendingId");
            if (string.IsNullOrEmpty(pendingId))
                return McpToolResult.Error("Parameter 'pendingId' is required");

            if (!_pendingEdits.TryGetValue(pendingId, out var pending))
                return McpToolResult.Error($"Pending edit '{pendingId}' not found");

            // Atomically transition from Pending to Rejected
            var prev = Interlocked.CompareExchange(ref pending.Status, (int)EditStatus.Rejected, (int)EditStatus.Pending);
            if (prev != (int)EditStatus.Pending)
            {
                var currentStatus = (EditStatus)pending.Status;
                return McpToolResult.Error($"Pending edit '{pendingId}' is already {currentStatus}");
            }

            try
            {
                await CleanUpAsync(accessor, pending);
            }
            catch (Exception ex)
            {
                return McpToolResult.Error($"Failed to clean up: {ex.Message}");
            }

            return McpToolResult.Success(new
            {
                pendingId,
                filePath = pending.FilePath,
                status = "Rejected",
                message = "Edit rejected and discarded."
            });
        }

        private static Task<McpToolResult> EditListPendingAsync()
        {
            var items = _pendingEdits.Values
                .OrderByDescending(p => p.CreatedAt)
                .Select(p =>
                {
                    var status = (EditStatus)p.Status;
                    var isExpired = status == EditStatus.Pending && DateTime.UtcNow - p.CreatedAt > ExpirationTimeout;
                    return new
                    {
                        pendingId = p.Id,
                        filePath = p.FilePath,
                        status = isExpired ? "Expired" : status.ToString(),
                        diffSummary = p.DiffSummary,
                        createdAt = p.CreatedAt.ToString("o"),
                        ageSeconds = (int)(DateTime.UtcNow - p.CreatedAt).TotalSeconds
                    };
                })
                .ToArray();

            return Task.FromResult(McpToolResult.Success(new
            {
                count = items.Length,
                pendingEdits = items
            }));
        }

        private static async Task CleanUpAsync(VsServiceAccessor accessor, PendingEdit pending)
        {
            // Close diff window on UI thread
            if (pending.DiffWindowFrame != null)
            {
                try
                {
                    await accessor.RunOnUIThreadAsync(() =>
                    {
                        // Unadvise InfoBar events
                        if (pending.InfoBarElement != null && pending.InfoBarCookie != 0)
                        {
                            try { pending.InfoBarElement.Unadvise(pending.InfoBarCookie); } catch { }
                        }

                        // Close diff window
                        try { pending.DiffWindowFrame.CloseFrame((uint)__FRAMECLOSE.FRAMECLOSE_NoSave); } catch { }
                    });
                }
                catch { }
            }

            // Delete temp file
            if (!string.IsNullOrEmpty(pending.TempFilePath))
            {
                try { File.Delete(pending.TempFilePath); } catch { }
            }

            // A snapshot keeps the left side stable if the source is edited.
            var tempDir = Path.Combine(Path.GetTempPath(), "VsMcp", "preview");
            var originalFile = Path.Combine(tempDir, $"{pending.Id}_original_{Path.GetFileName(pending.FilePath)}");
            try { if (File.Exists(originalFile)) File.Delete(originalFile); } catch { }

            // Remove from dictionary
            _pendingEdits.TryRemove(pending.Id, out _);
        }

        private static void CleanUpExpiredEdits(VsServiceAccessor accessor)
        {
            var now = DateTime.UtcNow;
            foreach (var kvp in _pendingEdits)
            {
                var pending = kvp.Value;
                if (now - pending.CreatedAt > ExpirationTimeout)
                {
                    var prev = Interlocked.CompareExchange(ref pending.Status, (int)EditStatus.Expired, (int)EditStatus.Pending);
                    if (prev == (int)EditStatus.Pending)
                    {
                        // Fire and forget cleanup
                        _ = CleanUpAsync(accessor, pending);
                    }
                    else if (prev != (int)EditStatus.Pending)
                    {
                        // Already resolved, just remove from dictionary if still there
                        _pendingEdits.TryRemove(kvp.Key, out _);
                    }
                }
            }
        }

        private class InfoBarEventHandler : IVsInfoBarUIEvents
        {
            private readonly PendingEdit _pending;
            private readonly VsServiceAccessor _accessor;

            public InfoBarEventHandler(PendingEdit pending, VsServiceAccessor accessor)
            {
                _pending = pending;
                _accessor = accessor;
            }

            public void OnActionItemClicked(IVsInfoBarUIElement infoBarUIElement, IVsInfoBarActionItem actionItem)
            {
                ThreadHelper.ThrowIfNotOnUIThread();

                var text = actionItem.Text;
                if (text == "Approve")
                {
                    var result = ThreadHelper.JoinableTaskFactory.Run(() => ApproveAsync(_accessor, _pending));
                    if (result.IsError)
                    {
                        var statusBar = (IVsStatusbar)Package.GetGlobalService(typeof(SVsStatusbar));
                        statusBar?.SetText(result.Content[0].Text);
                    }
                }
                else if (text == "Reject")
                {
                    var prev = Interlocked.CompareExchange(ref _pending.Status, (int)EditStatus.Rejected, (int)EditStatus.Pending);
                    if (prev == (int)EditStatus.Pending)
                    {
                        _ = CleanUpAsync(_accessor, _pending);
                    }
                }
            }

            public void OnClosed(IVsInfoBarUIElement infoBarUIElement)
            {
                // InfoBar was closed (X button) — treat as reject
                var prev = Interlocked.CompareExchange(ref _pending.Status, (int)EditStatus.Rejected, (int)EditStatus.Pending);
                if (prev == (int)EditStatus.Pending)
                {
                    _ = CleanUpAsync(_accessor, _pending);
                }
            }
        }
    }
}

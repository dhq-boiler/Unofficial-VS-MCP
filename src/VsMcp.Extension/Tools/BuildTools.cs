using System;
using System.Collections.Generic;
using System.IO;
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
    public static class BuildTools
    {
        public static void Register(McpToolRegistry registry, VsServiceAccessor accessor)
        {
            registry.Register(
                new McpToolDefinition(
                    "build_solution",
                    "Build the entire solution in Visual Studio. Use this instead of running MSBuild.exe from the command line.",
                    SchemaBuilder.Empty()),
                args => RunBuildAsync(accessor, "Build"));

            registry.Register(
                new McpToolDefinition(
                    "build_project",
                    "Build a specific project. If configuration/platform is passed, that combo is activated before building; otherwise the currently active solution configuration is used. The response includes the configuration/platform actually built.",
                    SchemaBuilder.Create()
                        .AddString("name", "Project name to build", required: true)
                        .AddString("configuration", "Solution configuration to build (e.g. 'Debug', 'Release'). Optional — defaults to the active configuration.")
                        .AddString("platform", "Solution platform to build (e.g. 'Any CPU', 'x64'). Optional — defaults to the active platform.")
                        .Build()),
                args => RunBuildAsync(accessor, "Build", args));

            registry.Register(
                new McpToolDefinition(
                    "clean",
                    "Clean the solution build output",
                    SchemaBuilder.Empty()),
                args => RunBuildAsync(accessor, "Clean"));

            registry.Register(
                new McpToolDefinition(
                    "rebuild",
                    "Clean and rebuild the entire solution (equivalent to clean followed by build_solution). Use this only when the user explicitly wants a forced rebuild — for a normal build, prefer build_solution (incremental, faster).",
                    SchemaBuilder.Empty()),
                args => RunBuildAsync(accessor, "Rebuild"));

            registry.Register(
                new McpToolDefinition(
                    "build_configuration",
                    "Get or set the active solution build configuration and platform. Call without parameters to list all available configurations.",
                    SchemaBuilder.Create()
                        .AddString("configuration", "Configuration name to set (e.g. 'Debug', 'Release')")
                        .AddString("platform", "Platform name to set (e.g. 'Any CPU', 'x64', 'x86')")
                        .Build()),
                args => BuildConfigurationAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "get_build_errors",
                    "Get build-produced errors and warnings (MSBuild/compiler output) from the Visual Studio Error List. Call this right after build_solution or build_project to check the build result. For the full Error List including IntelliSense and analyzer items, use error_list_get instead.",
                    SchemaBuilder.Empty()),
                args => GetBuildErrorsAsync(accessor));
        }

        private static void ShowOutputWindow(DTE2 dte)
        {
            // When focus guard is on, do not activate the Output tool window / Build pane:
            // the goal is to avoid interrupting whatever application currently has focus.
            if (FocusGuard.Enabled) return;

            try
            {
                var outputWindow = dte.ToolWindows.OutputWindow;
                outputWindow.Parent.Activate();

                // Activate the "Build" pane
                foreach (OutputWindowPane pane in outputWindow.OutputWindowPanes)
                {
                    try
                    {
                        // Match localized "Build" / "ビルド" pane by GUID
                        if (string.Equals(pane.Guid, "{1BD8A850-02D1-11D1-BEE7-00A0C913D1F8}", StringComparison.OrdinalIgnoreCase))
                        {
                            pane.Activate();
                            break;
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static bool IsCMakeFolderMode(DTE2 dte)
        {
            try
            {
                var solutionPath = dte.Solution?.FullName;
                if (string.IsNullOrEmpty(solutionPath))
                    return false;
                if (solutionPath.EndsWith(".sln", StringComparison.OrdinalIgnoreCase))
                    return false;
                // Folder open mode — treat as CMake if CMakeLists.txt exists at the root
                return File.Exists(Path.Combine(solutionPath, "CMakeLists.txt"));
            }
            catch
            {
                return false;
            }
        }

        private static readonly System.Threading.SemaphoreSlim BuildGate = new System.Threading.SemaphoreSlim(1, 1);

        private static async Task<McpToolResult> RunBuildAsync(VsServiceAccessor accessor, string action, JObject args = null)
        {
            var project = args?.Value<string>("name");
            if (args != null && string.IsNullOrWhiteSpace(project))
                return McpToolResult.Error("Parameter 'name' is required");
            if (!await BuildGate.WaitAsync(0)) return McpToolResult.Error("Another MCP build is in progress.");
            try
            {
                var dte = await accessor.GetDteAsync();
                var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
                BuildEvents events = null;
                _dispBuildEvents_OnBuildDoneEventHandler done = null;
                string config = null, platform = null;
                bool folder = false;
                try
                {
                    var error = await accessor.RunOnUIThreadAsync(() =>
                    {
                        if (dte.Debugger.CurrentMode != dbgDebugMode.dbgDesignMode)
                            return "Debugging is active. End the debug session before building.";
                        folder = IsCMakeFolderMode(dte);
                        if (folder) return project == null ? null : "Use build_solution in CMake folder mode.";
                        var sb = (SolutionBuild2)dte.Solution.SolutionBuild;
                        if (sb.BuildState == vsBuildState.vsBuildStateInProgress)
                            return "Visual Studio is already building.";
                        var unique = project == null ? null : FindProjectUniqueName(dte.Solution.Projects, project);
                        if (project != null && unique == null) return $"Project '{project}' not found";
                        if (args != null && (args["configuration"] != null || args["platform"] != null))
                        {
                            var failure = SelectConfiguration(sb, args, out _);
                            if (failure != null) return failure;
                        }
                        var active = sb.ActiveConfiguration as SolutionConfiguration2;
                        config = active?.Name;
                        platform = active?.PlatformName;
                        if (project != null && string.IsNullOrEmpty(config)) return "Active configuration unavailable.";
                        ShowOutputWindow(dte);
                        events = dte.Events.BuildEvents;
                        done = (scope, completedAction) =>
                        {
                            try { completion.TrySetResult(sb.LastBuildInfo); }
                            catch (Exception ex) { completion.TrySetException(ex); }
                        };
                        // An up-to-date build can finish before the dispatch call returns.
                        events.OnBuildDone += done;
                        if (project != null) sb.BuildProject(config, unique, false);
                        else if (action == "Clean") sb.Clean(false);
                        else if (action == "Rebuild") dte.ExecuteCommand("Build.RebuildSolution");
                        else sb.Build(false);
                        return (string)null;
                    });
                    if (error != null) return McpToolResult.Error(error);
                    if (folder)
                        return await ExecuteBuildCommandAndWaitAsync(accessor, dte, $"Build.{action}Solution", action);

                    using (var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(55)))
                    using (timeout.Token.Register(() => completion.TrySetCanceled()))
                    {
                        int failed;
                        try { failed = await completion.Task.ConfigureAwait(false); }
                        catch (OperationCanceledException)
                        {
                            return McpToolResult.Error($"{action} completion was not confirmed. VS may still be building. Check Build output before retrying.");
                        }
                        if (action == "Clean")
                            return failed == 0 ? McpToolResult.Success("Solution cleaned successfully")
                                : McpToolResult.Error($"Clean failed for {failed} project(s).");
                        bool success = failed == 0;
                        if (project != null)
                            return McpToolResult.Success(new { success, project, configuration = config, platform,
                                message = success ? $"Project '{project}' built successfully ({config}|{platform})"
                                    : $"Project '{project}' build failed ({config}|{platform})" });
                        return McpToolResult.Success(new { success, failedProjects = failed, configuration = config, platform,
                            message = success ? $"{action} succeeded ({config}|{platform})"
                                : $"{action} failed with {failed} project(s) having errors ({config}|{platform})" });
                    }
                }
                finally
                {
                    if (events != null && done != null)
                        await accessor.RunOnUIThreadAsync(() => { events.OnBuildDone -= done; });
                }
            }
            finally { BuildGate.Release(); }
        }

        // Build/Output pane GUID — same value as the localized "Build" / "ビルド" pane
        private const string BuildPaneGuid = "{1BD8A850-02D1-11D1-BEE7-00A0C913D1F8}";

        // Sln-mode completion: "========== Build: 1 succeeded, 0 failed, ... ==========" /
        // "========== ビルド: 成功 1, 失敗 0, ... =========="
        private static readonly System.Text.RegularExpressions.Regex BuildDoneSlnRegex =
            new System.Text.RegularExpressions.Regex(
                @"={3,}\s*(?:Build|Rebuild All|Clean|ビルド|すべてリビルド|クリーン)\s*[:：]\s*(?:succeeded\s+(?<ok_en>\d+)|成功\s+(?<ok_jp>\d+))\s*,\s*(?:failed\s+(?<ng_en>\d+)|失敗\s+(?<ng_jp>\d+))",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        // CMake folder-mode completion: no per-project counters, single line per build session.
        // Japanese (VS 2026): "すべてビルド が成功しました。" / "すべてリビルド が失敗しました。" / "すべてクリーン が成功しました。"
        // English (best-effort): "Build All succeeded." / "Rebuild All failed." / "Clean All succeeded."
        private static readonly System.Text.RegularExpressions.Regex BuildDoneFolderRegex =
            new System.Text.RegularExpressions.Regex(
                @"(?:^|\n)\s*すべて(?:ビルド|リビルド|クリーン)\s*が\s*(?<result_jp>成功|失敗)\s*しました。?\s*(?:\r?\n|$)" +
                @"|(?:^|\n)\s*(?:Build|Rebuild|Clean)\s+All\s+(?<result_en>succeeded|failed|FAILED)\.?\s*(?:\r?\n|$)",
                System.Text.RegularExpressions.RegexOptions.Compiled);

        private static string ReadBuildPaneText(DTE2 dte)
        {
            try
            {
                var outputWindow = dte.ToolWindows.OutputWindow;
                foreach (OutputWindowPane pane in outputWindow.OutputWindowPanes)
                {
                    try
                    {
                        if (!string.Equals(pane.Guid, BuildPaneGuid, StringComparison.OrdinalIgnoreCase))
                            continue;
                        var doc = pane.TextDocument;
                        if (doc == null) return string.Empty;
                        var ep = doc.EndPoint.CreateEditPoint();
                        ep.CharLeft(Math.Min(16384, Math.Max(0, doc.EndPoint.AbsoluteCharOffset - 1)));
                        return ep.GetText(doc.EndPoint);
                    }
                    catch { }
                }
            }
            catch { }
            return string.Empty;
        }

        private static void WriteToBuildPane(DTE2 dte, string text)
        {
            try
            {
                var outputWindow = dte.ToolWindows.OutputWindow;
                foreach (OutputWindowPane pane in outputWindow.OutputWindowPanes)
                {
                    try
                    {
                        if (string.Equals(pane.Guid, BuildPaneGuid, StringComparison.OrdinalIgnoreCase))
                        {
                            pane.OutputString(text);
                            return;
                        }
                    }
                    catch { }
                }
            }
            catch { }
        }

        /// <summary>
        /// CMake folder-mode fallback: SolutionBuild2.Build() doesn't drive CMake targets
        /// and SolutionBuild2.BuildState never transitions, so dispatch the IDE command
        /// and parse the Build output pane for completion markers.
        /// </summary>
        private static async Task<McpToolResult> ExecuteBuildCommandAndWaitAsync(
            VsServiceAccessor accessor, DTE2 dte, string commandName, string actionName)
        {
            // Inject a unique marker into the Build pane right before dispatch.
            // - If VS appends to the pane (sln mode): marker stays, new content follows it.
            // - If VS clears the pane (CMake folder mode): marker disappears; we treat
            //   the entire post-dispatch pane as new content.
            // This avoids the length-based race where a 2nd identical build of
            // "ninja: no work to do" produces output that matches the previous baseline.
            var marker = $"[VsMcp:{Guid.NewGuid():N}]";

            try
            {
                await accessor.RunOnUIThreadAsync(() =>
                {
                    if (dte.Debugger.CurrentMode != dbgDebugMode.dbgDesignMode) throw new InvalidOperationException("Debugging is active.");
                    WriteToBuildPane(dte, marker + "\n");
                    dte.ExecuteCommand(commandName);
                });
            }
            catch (Exception ex)
            {
                return McpToolResult.Error($"{actionName} command '{commandName}' failed to dispatch: {ex.Message}");
            }

            var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(55);
            while (true)
            {
                var fullText = await accessor.RunOnUIThreadAsync(() => ReadBuildPaneText(dte));

                string newText;
                var markerIdx = fullText.LastIndexOf(marker, StringComparison.Ordinal);
                if (markerIdx >= 0)
                {
                    // Marker still in pane — new content is everything after it
                    newText = fullText.Substring(markerIdx + marker.Length);
                }
                else
                {
                    // Marker is gone — VS cleared the pane; treat everything as new
                    newText = fullText;
                }

                // Try sln-mode pattern first (richer info: per-project counts)
                var slnMatch = BuildDoneSlnRegex.Match(newText);
                if (slnMatch.Success)
                {
                    int succeededCount = ParseInt(slnMatch.Groups["ok_en"].Value) + ParseInt(slnMatch.Groups["ok_jp"].Value);
                    int failedCount = ParseInt(slnMatch.Groups["ng_en"].Value) + ParseInt(slnMatch.Groups["ng_jp"].Value);
                    var ok = failedCount == 0;
                    return McpToolResult.Success(new
                    {
                        success = ok,
                        succeededProjects = succeededCount,
                        failedProjects = failedCount,
                        message = ok
                            ? $"{actionName} succeeded ({succeededCount} succeeded, {failedCount} failed)"
                            : $"{actionName} failed ({succeededCount} succeeded, {failedCount} failed)"
                    });
                }

                // Fall back to CMake folder-mode pattern (single succeeded/failed line)
                var folderMatch = BuildDoneFolderRegex.Match(newText);
                if (folderMatch.Success)
                {
                    var resultJp = folderMatch.Groups["result_jp"].Value;
                    var resultEn = folderMatch.Groups["result_en"].Value;
                    var ok = resultJp == "成功"
                        || string.Equals(resultEn, "succeeded", StringComparison.OrdinalIgnoreCase);
                    return McpToolResult.Success(new
                    {
                        success = ok,
                        succeededProjects = ok ? 1 : 0,
                        failedProjects = ok ? 0 : 1,
                        message = ok
                            ? $"{actionName} succeeded (CMake folder mode)"
                            : $"{actionName} failed (CMake folder mode)"
                    });
                }

                if (DateTime.UtcNow > deadline)
                    return McpToolResult.Error($"{actionName} completion not confirmed after 55 seconds. Check Build output before retrying.");

                await Task.Delay(1000).ConfigureAwait(false);
            }
        }

        private static int ParseInt(string s)
        {
            return int.TryParse(s, out var v) ? v : 0;
        }

        private static string SelectConfiguration(SolutionBuild2 sb, JObject args, out List<string> available)
        {
            var name = args.Value<string>("configuration");
            var platform = args.Value<string>("platform");
            var change = !string.IsNullOrEmpty(name) || !string.IsNullOrEmpty(platform);
            available = new List<string>();
            if (change)
            {
                if (sb.BuildState == vsBuildState.vsBuildStateInProgress) return "Visual Studio is already building.";
                var current = (SolutionConfiguration2)sb.ActiveConfiguration;
                if (string.IsNullOrEmpty(name)) name = current.Name;
                if (string.IsNullOrEmpty(platform)) platform = current.PlatformName;
            }
            SolutionConfiguration2 match = null;
            foreach (SolutionConfiguration2 candidate in sb.SolutionConfigurations)
            {
                var candidateName = candidate.Name;
                var candidatePlatform = candidate.PlatformName;
                available.Add($"{candidateName}|{candidatePlatform}");
                if (string.Equals(candidateName, name, StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(candidatePlatform, platform, StringComparison.OrdinalIgnoreCase))
                    match = candidate;
            }
            if (!change) return null;
            if (match == null)
                return $"Configuration '{name}|{platform}' not found. Available: {string.Join(", ", available)}";
            try { match.Activate(); }
            catch (Exception ex) { return $"Could not activate '{name}|{platform}': {ex.Message}"; }
            return null;
        }

        private static async Task<McpToolResult> BuildConfigurationAsync(VsServiceAccessor accessor, JObject args)
        {
            var dte = await accessor.GetDteAsync();
            return await accessor.RunOnUIThreadAsync(() =>
            {
                var sb = (SolutionBuild2)dte.Solution.SolutionBuild;
                bool change = !string.IsNullOrEmpty((string)args["configuration"]) || !string.IsNullOrEmpty((string)args["platform"]);
                if (change && dte.Debugger.CurrentMode != dbgDebugMode.dbgDesignMode)
                    return McpToolResult.Error("Cannot change configuration while debugging.");
                var error = SelectConfiguration(sb, args, out var available);
                if (error != null) return McpToolResult.Error(error);
                var active = (SolutionConfiguration2)sb.ActiveConfiguration;
                var activeConfiguration = active.Name;
                var activePlatform = active.PlatformName;
                if (!change) return McpToolResult.Success(new { activeConfiguration, activePlatform, available });
                return McpToolResult.Success(new { activeConfiguration, activePlatform, available,
                    message = $"Switched to {activeConfiguration}|{activePlatform}" });
            });
        }

        private static async Task<McpToolResult> GetBuildErrorsAsync(VsServiceAccessor accessor)
        {
            var dte = await accessor.GetDteAsync();
            return await accessor.RunOnUIThreadAsync(() =>
            {
                var errors = new List<object>();
                var errorList = dte.ToolWindows.ErrorList;
                var errorItems = errorList.ErrorItems;

                for (int i = 1; i <= errorItems.Count; i++)
                {
                    try
                    {
                        var item = errorItems.Item(i);
                        errors.Add(new
                        {
                            severity = GetSeverity(item),
                            description = item.Description,
                            file = item.FileName,
                            line = item.Line,
                            column = item.Column,
                            project = item.Project
                        });
                    }
                    catch { }
                }

                return McpToolResult.Success(new
                {
                    totalCount = errors.Count,
                    errors
                });
            });
        }

        private static string FindProjectUniqueName(Projects projects, string name)
        {
            foreach (Project project in projects)
            {
                try
                {
                    var result = FindProjectUniqueNameRecursive(project, name);
                    if (result != null)
                        return result;
                }
                catch { }
            }
            return null;
        }

        private static string FindProjectUniqueNameRecursive(Project project, string name)
        {
            // Solution folder — recurse into sub-projects
            if (project.Kind == "{66A26720-8FB5-11D2-AA7E-00C04F688DDE}")
            {
                if (project.ProjectItems != null)
                {
                    foreach (ProjectItem item in project.ProjectItems)
                    {
                        try
                        {
                            if (item.SubProject != null)
                            {
                                var result = FindProjectUniqueNameRecursive(item.SubProject, name);
                                if (result != null)
                                    return result;
                            }
                        }
                        catch { }
                    }
                }
                return null;
            }

            if (string.Equals(project.Name, name, StringComparison.OrdinalIgnoreCase))
                return project.UniqueName;

            return null;
        }

        private static string GetSeverity(ErrorItem item)
        {
            try
            {
                switch (item.ErrorLevel)
                {
                    case vsBuildErrorLevel.vsBuildErrorLevelHigh:
                        return "error";
                    case vsBuildErrorLevel.vsBuildErrorLevelMedium:
                        return "warning";
                    case vsBuildErrorLevel.vsBuildErrorLevelLow:
                        return "message";
                    default:
                        return "unknown";
                }
            }
            catch
            {
                return "unknown";
            }
        }
    }
}

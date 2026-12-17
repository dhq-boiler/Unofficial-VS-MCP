using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using VsMcp.Extension.McpServer;
using VsMcp.Extension.Services;
using VsMcp.Shared;
using VsMcp.Shared.Protocol;

namespace VsMcp.Extension.Tools
{
    public static class FocusGuardTools
    {
        public static void Register(McpToolRegistry registry, VsServiceAccessor accessor)
        {
            registry.Register(
                new McpToolDefinition(
                    "focus_guard_get",
                    "Get the background-operation policy and optional foreground audit status.",
                    SchemaBuilder.Empty()),
                args => GetAsync());

            registry.Register(
                new McpToolDefinition(
                    "focus_guard_set",
                    "Configure background operations for this VS instance (enabled by default). MCP avoids activating output panes and requests debugger foreground suppression when supported. VS and debuggee activation cannot be guaranteed.",
                    SchemaBuilder.Create()
                        .AddBoolean("enabled", "true to enable focus guard, false to disable it", required: true)
                        .AddBoolean("auditEnabled", "Enable sampled VS foreground auditing (default off; omit to keep current state)")
                        .Build()),
                args => SetAsync(accessor, args));

            registry.Register(
                new McpToolDefinition(
                    "focus_guard_audit_read",
                    "Read sampled transitions into or out of this VS instance. Auditing is opt-in, may miss short transitions, and records no titles or external application identities.",
                    SchemaBuilder.Create()
                        .AddInteger("limit", "Maximum number of events to return (default 100, capped at buffer size)")
                        .Build()),
                args => AuditReadAsync(args));

            registry.Register(
                new McpToolDefinition(
                    "focus_guard_audit_clear",
                    "Clear the buffered foreground-transition events so a subsequent focus_guard_audit_read starts from a clean slate. Useful right before running a test scenario. The lifetime totalObserved counter is preserved.",
                    SchemaBuilder.Empty()),
                args => AuditClearAsync());
        }

        private static Task<McpToolResult> GetAsync()
        {
            return Task.FromResult(McpToolResult.Success(new
            {
                enabled = FocusGuard.Enabled,
                auditEnabled = FocusAuditor.Enabled,
                lastDebuggerSuppressionRequest = FocusGuard.LastDebugSuppressionRequest,
                debuggerSuppressionRequested = FocusGuard.DebugSuppressionRequested,
                debuggerForegroundGuaranteed = false,
                limitation = FocusGuard.DebugLimit
            }));
        }

        private static async Task<McpToolResult> SetAsync(VsServiceAccessor accessor, JObject args)
        {
            var enabledToken = args?["enabled"];
            if (enabledToken == null || enabledToken.Type == JTokenType.Null)
                return McpToolResult.Error("Parameter 'enabled' is required");

            bool enabled;
            try
            {
                enabled = enabledToken.Value<bool>();
            }
            catch
            {
                return McpToolResult.Error("Parameter 'enabled' must be a boolean");
            }

            var audit = args?["auditEnabled"];
            if (audit != null && audit.Type != JTokenType.Boolean)
                return McpToolResult.Error("Parameter 'auditEnabled' must be a boolean");

            await accessor.RunOnUIThreadAsync(() =>
            {
                FocusGuard.SetEnabled(enabled);
                if (audit != null) FocusAuditor.SetEnabled(audit.Value<bool>());
            });
            return await GetAsync();
        }

        private static Task<McpToolResult> AuditReadAsync(JObject args)
        {
            int limit = 100;
            var limitToken = args?["limit"];
            if (limitToken != null && limitToken.Type != JTokenType.Null)
            {
                try { limit = limitToken.Value<int>(); } catch { }
            }
            if (limit <= 0) limit = 100;

            var (total, events) = FocusAuditor.ReadRecent(limit);

            var payload = new object[events.Count];
            for (int i = 0; i < events.Count; i++)
            {
                var e = events[i];
                payload[i] = new
                {
                    timestamp = e.Timestamp.ToString("o"),
                    visualStudioForeground = e.VisualStudioForeground,
                    focusGuardWasOn = e.FocusGuardWasOn,
                };
            }

            return Task.FromResult(McpToolResult.Success(new
            {
                totalObserved = total,
                bufferMax = FocusAuditor.MaxEvents,
                returnedCount = events.Count,
                events = payload,
            }));
        }

        private static Task<McpToolResult> AuditClearAsync()
        {
            FocusAuditor.Clear();
            return Task.FromResult(McpToolResult.Success(new
            {
                message = "Focus audit buffer cleared."
            }));
        }
    }
}

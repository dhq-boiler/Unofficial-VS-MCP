using System;
using System.Collections.Generic;
using System.Linq;
using Newtonsoft.Json.Linq;

namespace VsMcp.Shared
{
    public static class ComputerPolicy
    {
        public static bool IsIsolated(string desktop) =>
            desktop != null && desktop.StartsWith("VsMcp-", StringComparison.Ordinal)
            && desktop.Length == 38 && Guid.TryParseExact(desktop.Substring(6), "N", out _);

        public static bool ShouldHideLivePreview(string desktop, string[] arguments)
        {
            if (!IsIsolated(desktop)) return false;
            for (int i = 1; i + 1 < arguments.Length; i++)
                if (string.Equals(arguments[i], "/RootSuffix", StringComparison.OrdinalIgnoreCase))
                    return string.Equals(arguments[i + 1], "Exp", StringComparison.OrdinalIgnoreCase);
            return false;
        }

        public static bool CanOpen(string mode, string desktop) =>
            !string.IsNullOrEmpty(desktop) && (mode == "background" ||
            (mode == "isolated" && IsIsolated(desktop)) ||
            (mode == "interactive" && string.Equals(desktop, "Default", StringComparison.OrdinalIgnoreCase)));

        public static bool CanSend(string mode, bool foreground, bool consent, bool unchanged) =>
            mode == "interactive" && foreground && consent && unchanged;

        public static JObject Diff(IDictionary<string, JObject> before, IDictionary<string, JObject> after)
        {
            var added = new JArray(after.Keys.Except(before.Keys).Select(k => after[k]));
            var removed = new JArray(before.Keys.Except(after.Keys).Select(k => before[k]));
            var changed = new JArray(after.Keys.Intersect(before.Keys)
                .Where(k => !JToken.DeepEquals(before[k], after[k]))
                .Select(k => new JObject { ["before"] = before[k], ["after"] = after[k] }));
            return new JObject { ["hasChanges"] = added.Count + removed.Count + changed.Count > 0,
                ["added"] = added, ["removed"] = removed, ["changed"] = changed };
        }
    }
}

using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json.Linq;

namespace VsMcp.Shared
{
    public sealed class OutputLineSearch
    {
        private readonly Regex _regex;
        private readonly int _context;

        private OutputLineSearch(string pattern, int context)
        {
            if (!string.IsNullOrEmpty(pattern))
                _regex = new Regex(pattern, RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(250));
            _context = context;
        }

        public bool HasPattern => _regex != null;

        public static JObject AddOptions(SchemaBuilder builder, string patternName, string description)
        {
            var schema = builder.AddString(patternName, description)
                .AddInteger("contextLines", "Lines before and after each match (default 0, range 0 to 20)")
                .Build();
            schema["properties"]["contextLines"]["minimum"] = 0;
            schema["properties"]["contextLines"]["maximum"] = 20;
            return schema;
        }

        public static string Parse(JObject args, string patternName, out OutputLineSearch search)
        {
            search = null;
            var pattern = args[patternName];
            if (pattern != null && pattern.Type != JTokenType.String)
                return patternName + " must be a string";
            var context = args["contextLines"];
            int count = 0;
            if (context != null && (context.Type != JTokenType.Integer ||
                !int.TryParse(context.ToString(), out count) || count < 0 || count > 20))
                return "contextLines must be an integer from 0 to 20";
            if (count > 0 && string.IsNullOrEmpty((string)pattern))
                return "contextLines requires " + patternName;
            try { search = new OutputLineSearch((string)pattern, count); }
            catch (ArgumentException ex) { return "Invalid regex pattern: " + ex.Message; }
            return null;
        }

        public (string Content, int Matches, int Returned, bool Truncated) Apply(string content, int tail = 0)
        {
            var lines = content.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None);
            if (!HasPattern)
            {
                int count = tail > 0 ? Math.Min(tail, lines.Length) : lines.Length;
                return (string.Join("\n", lines, lines.Length - count, count), 0, count, count < lines.Length);
            }

            var selected = new List<int>();
            int matches = 0;
            int previousEnd = -1;
            for (int i = 0; i < lines.Length; i++)
            {
                if (!_regex.IsMatch(lines[i])) continue;
                matches++;
                int start = Math.Max(previousEnd + 1, i - _context);
                previousEnd = Math.Min(lines.Length - 1, i + _context);
                for (int n = start; n <= previousEnd; n++) selected.Add(n);
            }

            int first = tail > 0 ? Math.Max(0, selected.Count - tail) : 0;
            var result = new StringBuilder();
            for (int n = first; n < selected.Count; n++)
            {
                if (n > first)
                {
                    result.Append('\n');
                    if (_context > 0 && selected[n] > selected[n - 1] + 1) result.Append("--\n");
                }
                result.Append(lines[selected[n]]);
            }
            return (result.ToString(), matches, selected.Count - first, first > 0);
        }
    }
}

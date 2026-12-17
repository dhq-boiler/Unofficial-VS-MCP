using System;
using System.Linq;
using Newtonsoft.Json.Linq;
using VsMcp.Shared;

Check("Includes context before and after a match", WithContext(1),
    "skip\r\nbefore\nERROR: failure\r\nafter\nskip", ("before\nERROR: failure\nafter", 1, 3, false));
Check("Overlapping ranges return each source line once and count each matching line", WithContext(2),
    "first\nsecond\nerror\nerror\nfifth\nsixth\nomitted", ("first\nsecond\nerror\nerror\nfifth\nsixth", 2, 6, false));
Check("Adjacent ranges have no separator", WithContext(1),
    "before\nerror one\nafter\nbefore\nerror two\nafter",
    ("before\nerror one\nafter\nbefore\nerror two\nafter", 2, 6, false));

const string separated = "before one\nerror one\nafter one\nomitted\nbefore two\nerror two\nafter two";
Check("Separated ranges use a marker that does not count as a returned line", WithContext(1),
    separated, ("before one\nerror one\nafter one\n--\nbefore two\nerror two\nafter two", 2, 6, false));
Check("Tail counts selected source lines across gaps", WithContext(1),
    separated, ("after one\n--\nbefore two\nerror two\nafter two", 2, 4, true), tail: 4);
Check("Tail can leave only context and never adds a leading separator", WithContext(1),
    separated, ("after two", 2, 1, true), tail: 1);
Check("Tail equal to the selected line count does not truncate", WithContext(1),
    separated, ("before one\nerror one\nafter one\n--\nbefore two\nerror two\nafter two", 2, 6, false), tail: 6);
Check("Ranges are clipped to the first and last source lines", WithContext(2),
    "error first\na\nb\nc\nd\ne\nerror last", ("error first\na\nb\n--\nd\ne\nerror last", 2, 6, false));
Check("Maximum context selects exactly twenty lines on each side", WithContext(20),
    string.Join("\n", Enumerable.Range(0, 43).Select(i => i == 21 ? "error" : $"line {i}")),
    (string.Join("\n", Enumerable.Range(1, 41).Select(i => i == 21 ? "error" : $"line {i}")), 1, 41, false));
Check("No match returns empty content and zero line counts", WithContext(1),
    "first\nlast", ("", 0, 0, false), tail: 1);

var patternOnly = new JObject { ["pattern"] = "^error" };
Check("Omitted context keeps case-insensitive regex filtering without separators", patternOnly,
    "ERROR one\r\nignored\nerror two\r\n", ("ERROR one\nerror two", 2, 2, false));
Check("Explicit zero context preserves match-only tail behavior", WithContext(0),
    separated, ("error two", 2, 1, true), tail: 1);
Check("Several hits on one line still count as one matching line", WithContext(0),
    "error error\nnone", ("error error", 1, 1, false));
Check("Zero tail preserves blank lines and normalizes CRLF without a pattern", new JObject(),
    "first\r\n\r\nlast\r\n", ("first\n\nlast\n", 0, 4, false), hasPattern: false);
Check("A blank pattern preserves the unfiltered tail and final empty line",
    new JObject { ["pattern"] = "", ["contextLines"] = 0 },
    "first\r\nlast\r\n", ("last\n", 0, 2, true), tail: 2, hasPattern: false);
Check("An empty output has a single split line without a pattern", new JObject(),
    "", ("", 0, 1, false), hasPattern: false);
Check("Regex can select the empty line left by a trailing newline",
    new JObject { ["pattern"] = "^$", ["contextLines"] = 1 }, "first\nlast\n", ("last\n", 1, 2, false));
Check("The debugger can use its own pattern option name",
    new JObject { ["debugOutputPattern"] = "error", ["contextLines"] = 1 },
    "before\nERROR\nafter", ("before\nERROR\nafter", 1, 3, false), patternName: "debugOutputPattern");

Reject("Malformed regex", new JObject { ["pattern"] = "[" }, "Invalid regex pattern: ");
Reject("Numeric pattern", new JObject { ["pattern"] = 123 }, "pattern must be a string");
Reject("Null pattern", new JObject { ["pattern"] = JValue.CreateNull() }, "pattern must be a string");
Reject("Negative context", WithContext(-1), "contextLines must be an integer from 0 to 20");
Reject("Context above the maximum", WithContext(21), "contextLines must be an integer from 0 to 20");
Reject("Context beyond Int32", WithContext((long)int.MaxValue + 1), "contextLines must be an integer from 0 to 20");
Reject("Fractional context", WithContext(1.5), "contextLines must be an integer from 0 to 20");
Reject("Numeric string context", WithContext("1"), "contextLines must be an integer from 0 to 20");
Reject("Null context", WithContext(JValue.CreateNull()), "contextLines must be an integer from 0 to 20");
Reject("Positive context without a pattern", new JObject { ["contextLines"] = 1 },
    "contextLines requires pattern");
Reject("Positive context with an empty pattern", new JObject { ["pattern"] = "", ["contextLines"] = 1 },
    "contextLines requires pattern");
Reject("Missing debugger pattern names the expected option", WithContext(1),
    "contextLines requires debugOutputPattern", patternName: "debugOutputPattern");

var schema = OutputLineSearch.AddOptions(SchemaBuilder.Create().AddInteger("tail", "Tail limit"),
    "debugOutputPattern", "Regex pattern");
var properties = schema["properties"];
Require((string)properties["tail"]["type"] == "integer" &&
    (string)properties["debugOutputPattern"]["type"] == "string" &&
    (string)properties["contextLines"]["type"] == "integer" &&
    (int)properties["contextLines"]["minimum"] == 0 &&
    (int)properties["contextLines"]["maximum"] == 20 &&
    schema["required"] == null,
    "The schema preserves existing options and advertises an optional pattern and bounded integer context.");
Console.WriteLine("PASS Schema options");

static JObject WithContext(JToken context) => new JObject { ["pattern"] = "error", ["contextLines"] = context };

static void Check(string name, JObject args, string content,
    (string Content, int Matches, int Returned, bool Truncated) expected,
    int tail = 0, bool hasPattern = true, string patternName = "pattern")
{
    var error = OutputLineSearch.Parse(args, patternName, out var search);
    Require(error == null && search != null, $"{name}: expected a valid search, got {error}");
    Require(search.HasPattern == hasPattern, $"{name}: expected HasPattern to be {hasPattern}");
    var actual = search.Apply(content, tail);
    Require(expected.Equals(actual),
        $"{name}: expected {JToken.FromObject(expected)}, got {JToken.FromObject(actual)}");
    Console.WriteLine("PASS " + name);
}

static void Reject(string name, JObject args, string expectedError, string patternName = "pattern")
{
    var error = OutputLineSearch.Parse(args, patternName, out var search);
    bool matches = expectedError == "Invalid regex pattern: "
        ? error?.StartsWith(expectedError, StringComparison.Ordinal) == true
        : error == expectedError;
    Require(matches && search == null, $"{name}: expected rejection with '{expectedError}', got '{error}'");
    Console.WriteLine("PASS " + name);
}

static void Require(bool condition, string message)
{
    if (!condition)
        throw new Exception(message);
}

using System;
using System.Collections.Generic;
using Newtonsoft.Json.Linq;
using VsMcp.Shared;

const string guid = "00112233445566778899aabbccddeeff";
const string isolated = "VsMcp-" + guid;

var exp = new[] { "devenv.exe", "/RootSuffix", "Exp", "sample.sln" };
Check("Guard isolated Exp", ComputerPolicy.ShouldHideLivePreview(isolated, exp), true);
Check("Never hide on the normal desktop", ComputerPolicy.ShouldHideLivePreview("Default", exp), false);
Check("Unknown desktop", ComputerPolicy.ShouldHideLivePreview(null, exp), false);
Check("Ordinary profile", ComputerPolicy.ShouldHideLivePreview(isolated, new[] { "devenv.exe", "sample.sln" }), false);
Check("Other suffix", ComputerPolicy.ShouldHideLivePreview(isolated, new[] { "devenv.exe", "/RootSuffix", "Test" }), false);
Check("Incomplete option", ComputerPolicy.ShouldHideLivePreview(isolated, new[] { "devenv.exe", "/RootSuffix" }), false);

var desktops = new (string Name, bool Isolated, bool Interactive)[]
{
    (null, false, false),
    ("", false, false),
    ("Default", false, true),
    ("dEfAuLt", false, true),
    ("Default ", false, false),
    ("Winlogon", false, false),
    (isolated, true, false),
    ("VsMcp-00112233445566778899AABBCCDDEEFF", true, false),
    ("vsmcp-" + guid, false, false),
    ("VsMcp-00112233-4455-6677-8899-aabbccddeeff", false, false),
    ("VsMcp-00112233445566778899aabbccddeefg", false, false),
    ("VsMcp-00112233445566778899aabbccddeef", false, false),
    (isolated + "0", false, false)
};

foreach (var desktop in desktops)
{
    string name = desktop.Name ?? "<null>";
    Check($"Preview policy [{name}]", ComputerPolicy.ShouldHideLivePreview(desktop.Name, exp), desktop.Isolated);
    Check($"Isolated desktop name [{name}]", ComputerPolicy.IsIsolated(desktop.Name), desktop.Isolated);
    Check($"Background can open [{name}]", ComputerPolicy.CanOpen("background", desktop.Name),
        !string.IsNullOrEmpty(desktop.Name));
    Check($"Isolated can open [{name}]", ComputerPolicy.CanOpen("isolated", desktop.Name), desktop.Isolated);
    Check($"Interactive can open [{name}]", ComputerPolicy.CanOpen("interactive", desktop.Name), desktop.Interactive);
    foreach (string mode in new[] { null, "", "unknown", "INTERACTIVE", "Isolated", "Background" })
    {
        Check($"Mode [{mode ?? "<null>"}] cannot open [{name}]", ComputerPolicy.CanOpen(mode, desktop.Name), false);
    }
}

foreach (string mode in new[] { "interactive", "background", "isolated", "unknown", "Interactive", "", null })
foreach (bool foreground in new[] { false, true })
foreach (bool consent in new[] { false, true })
foreach (bool unchanged in new[] { false, true })
{
    bool expected = mode == "interactive" && (foreground, consent, unchanged) == (true, true, true);
    Check($"Physical input for [{mode ?? "<null>"}], foreground={foreground}, consent={consent}, unchanged={unchanged}",
        ComputerPolicy.CanSend(mode, foreground, consent, unchanged), expected);
}

CheckDiff("Empty snapshots have no changes", Snapshot(), Snapshot(),
    @"{ 'hasChanges': false, 'added': [], 'removed': [], 'changed': [] }");
CheckDiff("Snapshot order and object property order do not affect equality",
    Snapshot(("a", "{ 'x': 1, 'y': [2, 3] }"), ("b", "{ 'x': 4 }")),
    Snapshot(("b", "{ 'x': 4 }"), ("a", "{ 'y': [2, 3], 'x': 1 }")),
    @"{ 'hasChanges': false, 'added': [], 'removed': [], 'changed': [] }");
CheckDiff("A nested array order change is reported even when no keys change",
    Snapshot(("a", "{ 'values': [1, 2] }")), Snapshot(("a", "{ 'values': [2, 1] }")),
    @"{ 'hasChanges': true, 'added': [], 'removed': [],
        'changed': [{ 'before': { 'values': [1, 2] }, 'after': { 'values': [2, 1] } }] }");
CheckDiff("Added rows follow after order and removed rows follow before order",
    Snapshot(("remove-z", "{ 'id': 'remove-z' }"), ("change-a", "{ 'n': 1 }"),
        ("remove-a", "{ 'id': 'remove-a' }"), ("change-z", "{ 'n': 2 }"), ("same", "{ 'n': 5 }")),
    Snapshot(("add-z", "{ 'id': 'add-z' }"), ("change-z", "{ 'n': 20 }"),
        ("same", "{ 'n': 5 }"), ("add-a", "{ 'id': 'add-a' }"), ("change-a", "{ 'n': 10 }")),
    @"{ 'hasChanges': true,
        'added': [{ 'id': 'add-z' }, { 'id': 'add-a' }],
        'removed': [{ 'id': 'remove-z' }, { 'id': 'remove-a' }],
        'changed': [
          { 'before': { 'n': 2 }, 'after': { 'n': 20 } },
          { 'before': { 'n': 1 }, 'after': { 'n': 10 } }
        ] }");
CheckDiff("An addition alone sets hasChanges", Snapshot(), Snapshot(("a", "{ 'n': 1 }")),
    @"{ 'hasChanges': true, 'added': [{ 'n': 1 }], 'removed': [], 'changed': [] }");
CheckDiff("A removal alone sets hasChanges", Snapshot(("a", "{ 'n': 1 }")), Snapshot(),
    @"{ 'hasChanges': true, 'added': [], 'removed': [{ 'n': 1 }], 'changed': [] }");

Console.WriteLine("All ComputerPolicy checks passed.");

static void Check(string name, bool actual, bool expected)
{
    if (actual != expected)
        throw new InvalidOperationException($"{name}: expected {expected}, got {actual}.");
}

static IDictionary<string, JObject> Snapshot(params (string Key, string Json)[] entries)
{
    var result = new Dictionary<string, JObject>();
    foreach (var entry in entries)
        result.Add(entry.Key, JObject.Parse(entry.Json));
    return result;
}

static void CheckDiff(string name, IDictionary<string, JObject> before, IDictionary<string, JObject> after, string json)
{
    var expected = JObject.Parse(json);
    var actual = ComputerPolicy.Diff(before, after);
    if (!JToken.DeepEquals(expected, actual))
        throw new InvalidOperationException($"{name}: expected {expected}, got {actual}.");
}

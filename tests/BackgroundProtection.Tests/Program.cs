using System;
using System.IO;
using System.Linq;
using System.Text;
using VsMcp.Extension.Tools;

var fixtureRoot = Path.GetFullPath(Path.GetTempPath());
var root = Path.GetFullPath(Path.Combine(fixtureRoot, "VsMcpBackgroundProtectionTests-" + Guid.NewGuid().ToString("N")));
Require(string.Equals(Path.GetDirectoryName(root), fixtureRoot.TrimEnd(Path.DirectorySeparatorChar),
    StringComparison.OrdinalIgnoreCase), "The fixture directory must be a direct child of the temporary directory.");
Directory.CreateDirectory(root);

try
{
    Check("An unchanged file can be shortened without retaining old bytes", () =>
    {
        var path = Path.Combine(root, "shorten.txt");
        File.WriteAllText(path, "long original with trailing text");
        var version = DiskEditVersion.Capture(path);
        Require(version.Exists && version.ReadText() == "long original with trailing text", "Capture should return the original text.");

        version.Write(path, "短文");
        Require(File.ReadAllText(path) == "短文", "The new content should replace the entire old file.");
    });

    Check("An intervening edit with equal length and timestamp is rejected and preserved", () =>
    {
        var path = Path.Combine(root, "changed.txt");
        File.WriteAllText(path, "original");
        var modified = File.GetLastWriteTimeUtc(path);
        var version = DiskEditVersion.Capture(path);
        File.WriteAllText(path, "external");
        File.SetLastWriteTimeUtc(path, modified);
        Require(File.GetLastWriteTimeUtc(path) == modified, "The test requires identical timestamps.");
        var external = File.ReadAllBytes(path);

        Throws<IOException>(() => version.Verify(DiskEditVersion.Capture(path)), "Edit conflict");
        Throws<IOException>(() => version.Write(path, "requested"), "Edit conflict");
        Require(File.ReadAllBytes(path).SequenceEqual(external), "The conflict must preserve the intervening edit byte for byte.");
    });

    Check("A rewrite of identical text with a new timestamp invalidates the proposal", () =>
    {
        var path = Path.Combine(root, "timestamp.txt");
        File.WriteAllText(path, "original");
        var version = DiskEditVersion.Capture(path);
        File.SetLastWriteTimeUtc(path, File.GetLastWriteTimeUtc(path).AddSeconds(5));

        Throws<IOException>(() => version.Verify(DiskEditVersion.Capture(path)), "Edit conflict");
        Throws<IOException>(() => version.Write(path, "requested"), "Edit conflict");
        Require(File.ReadAllText(path) == "original", "The metadata conflict should preserve the file.");
    });

    Check("A byte-level change conflicts even when decoded text is unchanged", () =>
    {
        var path = Path.Combine(root, "encoding.txt");
        File.WriteAllText(path, "同じ内容", new UTF8Encoding(false));
        var version = DiskEditVersion.Capture(path);
        File.WriteAllText(path, "同じ内容", Encoding.Unicode);
        var external = File.ReadAllBytes(path);
        Require(version.ReadText() == File.ReadAllText(path), "The test requires identical decoded text.");

        Throws<IOException>(() => version.Write(path, "requested"), "Edit conflict");
        Require(File.ReadAllBytes(path).SequenceEqual(external), "The edit should preserve the externally changed encoding.");
    });

    Check("A file deleted after capture stays deleted", () =>
    {
        var path = Path.Combine(root, "deleted.txt");
        File.WriteAllText(path, "original");
        var version = DiskEditVersion.Capture(path);
        File.Delete(path);

        Throws<IOException>(() => version.Verify(DiskEditVersion.Capture(path)), "Edit conflict");
        Throws<IOException>(() => version.Write(path, "requested"));
        Require(!File.Exists(path), "An edit of a deleted file must never recreate it.");
    });

    Check("An empty file created after capture is preserved", () =>
    {
        var path = Path.Combine(root, "created-externally.txt");
        var version = DiskEditVersion.Capture(path);
        File.WriteAllBytes(path, Array.Empty<byte>());
        var current = DiskEditVersion.Capture(path);
        Require(!version.Exists && current.Exists && version.ReadText() == current.ReadText(),
            "Missing and empty files should have different existence states.");

        Throws<IOException>(() => version.Verify(current), "Edit conflict");
        Throws<IOException>(() => version.Write(path, "requested"), "Edit conflict");
        Require(File.ReadAllBytes(path).Length == 0, "A create request must never overwrite a file created in the meantime.");
    });

    Check("Creating a file can create missing parent directories", () =>
    {
        var path = Path.Combine(root, "new-directory", "new.txt");
        var version = DiskEditVersion.Capture(path);
        Require(!version.Exists, "The path with a missing parent should be absent.");
        version.Verify(DiskEditVersion.Capture(path));

        version.Write(path, "作成");
        Require(File.ReadAllText(path) == "作成", "A file absent at capture and write should be created.");
    });

    Check("A unique ordinal replacement preserves the surrounding text and newlines", () =>
    {
        var result = DiskEditVersion.ReplaceUnique("Keep\r\nneedle\r\nNEEDLE\n", "needle", "置換");
        Require(result == "Keep\r\n置換\r\nNEEDLE\n", "Only the exact occurrence should be replaced.");
    });

    Check("Missing, empty, and ambiguous replacement anchors are rejected", () =>
    {
        Throws<ArgumentException>(() => DiskEditVersion.ReplaceUnique("original", "", "requested"), "oldText");
        Throws<InvalidOperationException>(() => DiskEditVersion.ReplaceUnique("original", "ORIGINAL", "requested"), "not found");
        Throws<InvalidOperationException>(() => DiskEditVersion.ReplaceUnique("same same", "same", "requested"), "multiple times");
        Throws<InvalidOperationException>(() => DiskEditVersion.ReplaceUnique("aaaaa", "aaa", "requested"), "multiple times");
    });

    Check("Completed writes and pre-write conflicts leave no staging files or backups", () =>
    {
        foreach (string pattern in new[] { "*.tmp", "*.bak" })
        {
            Require(!Directory.EnumerateFiles(root, pattern, SearchOption.AllDirectories).Any(),
                $"No {pattern} artifacts should remain after these edits.");
        }
    });

    EditorFileEditChecks.Run(root, Check, Require, (action, message) => Throws<IOException>(action, message));
}
finally
{
    Directory.Delete(root, true);
}

Check("Physical input requires a literal boolean true", () =>
{
    Require(UiInputPolicy.AllowsPhysicalInput(true), "Boolean true should opt in to physical input.");
    foreach (object value in new object[] { null, false, "true", "TRUE", 1, 1L, 1.0, new[] { true } })
    {
        Require(!UiInputPolicy.AllowsPhysicalInput(value),
            $"Physical input must be denied for {value?.GetType().Name ?? "null"} value {value}.");
    }
});

Check("Debuggee selection requires a sole process or a current valid selection", () =>
{
    Require(UiInputPolicy.SelectDebuggeeProcessId(Array.Empty<int>(), 42) == 0, "A stale selection cannot identify a missing process.");
    Require(UiInputPolicy.SelectDebuggeeProcessId(new[] { 42 }, null) == 42, "A sole valid process should be selected.");
    Require(UiInputPolicy.SelectDebuggeeProcessId(new[] { -1 }, null) == 0, "An invalid process ID should not be selected.");
    Require(UiInputPolicy.SelectDebuggeeProcessId(new[] { 42, 43 }, null) == 0, "Multiple processes without a selection are ambiguous.");
    Require(UiInputPolicy.SelectDebuggeeProcessId(new[] { 42, 43 }, 41) == 0, "A selection outside the debug session is invalid.");
    Require(UiInputPolicy.SelectDebuggeeProcessId(new[] { 42, 43 }, 43) == 43, "The current selection should win over enumeration order.");
});

Check("Window hit bounds include top and left and exclude bottom and right", () =>
{
    Require(UiInputPolicy.ContainsPoint(-200, -10, -175, 15, -200, -10), "Top-left corner should be inside.");
    Require(UiInputPolicy.ContainsPoint(-200, -10, -175, 15, -176, 14), "Last pixel should be inside.");
    Require(!UiInputPolicy.ContainsPoint(-200, -10, -175, 15, -175, 14), "Right edge should be outside.");
    Require(!UiInputPolicy.ContainsPoint(-200, -10, -175, 15, -176, 15), "Bottom edge should be outside.");
    Require(!UiInputPolicy.ContainsPoint(-200, -10, -175, 15, -201, -10), "Points left of the window should be outside.");
    Require(!UiInputPolicy.ContainsPoint(-200, -10, -175, 15, -200, -11), "Points above the window should be outside.");
    Require(!UiInputPolicy.ContainsPoint(0, 0, 0, 0, 0, 0), "An empty window rectangle must be rejected.");
});

Check("Input can start only when the full step fits strictly before the deadline", () =>
{
    const int deadline = 30_000;
    Require(UiInputPolicy.HasTimeFor(deadline - 1, 0, deadline), "An immediate action can start just before the deadline.");
    Require(!UiInputPolicy.HasTimeFor(deadline, 0, deadline), "The exact deadline must stop new work.");
    Require(!UiInputPolicy.HasTimeFor(deadline + 1, 0, deadline), "An expired operation must stop.");
    Require(UiInputPolicy.HasTimeFor(deadline - 101, 100, deadline), "A step that fits can start.");
    Require(!UiInputPolicy.HasTimeFor(deadline - 100, 100, deadline), "A step ending at the deadline must not start.");
    Require(!UiInputPolicy.HasTimeFor(0, 100_000, deadline), "A drag longer than the full budget must not start.");
    Require(!UiInputPolicy.HasTimeFor(long.MaxValue, 100, deadline), "Large elapsed values must fail without overflow.");
    Require(!UiInputPolicy.HasTimeFor(0, -1, deadline), "An invalid negative duration must not grant more time.");
});

Check("Cursor restoration requires every condition to still hold", () =>
{
    Require(UiInputPolicy.MayRestoreCursor(true, true, true, true, true), "The cursor can be restored when all conditions hold.");
    Require(!UiInputPolicy.MayRestoreCursor(false, true, true, true, true), "An opt-out must be respected.");
    Require(!UiInputPolicy.MayRestoreCursor(true, false, true, true, true), "A cursor that was not moved must be left alone.");
    Require(!UiInputPolicy.MayRestoreCursor(true, true, false, true, true), "The cursor must be left alone after the deadline.");
    Require(!UiInputPolicy.MayRestoreCursor(true, true, true, false, true), "The cursor must be left alone after foreground changes.");
    Require(!UiInputPolicy.MayRestoreCursor(true, true, true, true, false), "Independent cursor movement must be preserved.");
});

UiTools.CheckActions(Check, Require);

static void Check(string name, Action test)
{
    test();
    Console.WriteLine("PASS " + name);
}

static void Require(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static void Throws<T>(Action action, string messagePart = null) where T : Exception
{
    try { action(); }
    catch (T ex) when (messagePart == null || ex.Message.IndexOf(messagePart, StringComparison.Ordinal) >= 0) { return; }
    throw new InvalidOperationException("Expected " + typeof(T).Name + ": " + messagePart);
}

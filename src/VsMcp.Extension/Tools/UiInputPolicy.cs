namespace VsMcp.Extension.Tools;

internal static class UiInputPolicy
{
    internal static bool AllowsPhysicalInput(object value) => value is bool allowed && allowed;

    internal static int SelectDebuggeeProcessId(int[] processIds, int? selectedPid)
    {
        if (processIds.Length == 1)
            return System.Math.Max(0, processIds[0]);
        if (selectedPid.GetValueOrDefault() > 0 && System.Array.IndexOf(processIds, selectedPid.Value) >= 0)
            return selectedPid.Value;
        return 0;
    }

    internal static bool ContainsPoint(int left, int top, int right, int bottom, int x, int y) =>
        x >= left && y >= top && x < right && y < bottom;

    internal static bool HasTimeFor(long elapsedMilliseconds, int pendingMilliseconds, int deadlineMilliseconds) =>
        elapsedMilliseconds >= 0 && pendingMilliseconds >= 0 &&
        elapsedMilliseconds < (long)deadlineMilliseconds - pendingMilliseconds;

    internal static bool MayRestoreCursor(bool requested, bool moved, bool withinDeadline,
        bool targetForeground, bool atExpectedPoint) =>
        requested && moved && withinDeadline && targetForeground && atExpectedPoint;
}

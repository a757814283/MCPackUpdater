namespace McPack.Core;

internal static class PathUtilities
{
    internal static StringComparison Comparison { get; } =
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    internal static StringComparer Comparer { get; } =
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    internal static bool AreEqual(string left, string right)
    {
        return string.Equals(left, right, Comparison);
    }
}

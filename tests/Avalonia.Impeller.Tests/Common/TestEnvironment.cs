using System;

namespace DashStudio.Tests;

/// <summary>Environment-variable helper for the standalone test suite. It keeps
/// the <c>YUANSTUDIO_&lt;suffix&gt;</c> / legacy <c>DASHSTUDIO_&lt;suffix&gt;</c>
/// pair in sync and restores both names exactly.</summary>
internal static class TestEnvironment
{
    private const string Prefix = "YUANSTUDIO_";
    private const string LegacyPrefix = "DASHSTUDIO_";

    public readonly record struct Snapshot(string? NewValue, string? LegacyValue);

    public static string Name(string suffix) => Prefix + suffix;

    public static string LegacyName(string suffix) => LegacyPrefix + suffix;

    public static string? Get(string suffix) =>
        Environment.GetEnvironmentVariable(Name(suffix))
        ?? Environment.GetEnvironmentVariable(LegacyName(suffix));

    public static string? GetNamed(string? fullName)
    {
        if (string.IsNullOrEmpty(fullName))
            return null;
        if (fullName.StartsWith(Prefix, StringComparison.Ordinal))
            return Get(fullName[Prefix.Length..]);
        if (fullName.StartsWith(LegacyPrefix, StringComparison.Ordinal))
            return Get(fullName[LegacyPrefix.Length..]);
        return Environment.GetEnvironmentVariable(fullName);
    }

    public static Snapshot Capture(string suffix) => new(
        Environment.GetEnvironmentVariable(Name(suffix)),
        Environment.GetEnvironmentVariable(LegacyName(suffix)));

    public static void Set(string suffix, string? value)
    {
        Environment.SetEnvironmentVariable(Name(suffix), value);
        Environment.SetEnvironmentVariable(LegacyName(suffix), value);
    }

    public static void Restore(string suffix, Snapshot snapshot)
    {
        Environment.SetEnvironmentVariable(Name(suffix), snapshot.NewValue);
        Environment.SetEnvironmentVariable(LegacyName(suffix), snapshot.LegacyValue);
    }
}

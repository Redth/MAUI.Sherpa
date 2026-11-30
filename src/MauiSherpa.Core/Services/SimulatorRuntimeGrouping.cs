using System.Text.RegularExpressions;
using MauiSherpa.Core.Interfaces;

namespace MauiSherpa.Core.Services;

public record SimulatorRuntimeGroup(
    string Key,
    string Name,
    string Platform,
    Version Version,
    IReadOnlyList<SimulatorRuntime> Members)
{
    public IReadOnlyList<SimulatorDeviceType> GetDeviceTypes(IReadOnlyList<SimulatorDeviceType> fallback) =>
        Members.SelectMany(runtime => runtime.SupportedDeviceTypes ?? fallback)
            .DistinctBy(device => device.Identifier)
            .ToArray();

    public SimulatorRuntime? ResolveRuntime(string? deviceTypeId, IReadOnlyList<SimulatorDeviceType> fallback)
    {
        if (deviceTypeId == null)
            return null;

        return Members.FirstOrDefault(runtime => runtime.IsAvailable &&
                   runtime.SupportedDeviceTypes?.Any(device => device.Identifier == deviceTypeId) == true)
            ?? Members.FirstOrDefault(runtime => runtime.IsAvailable &&
                runtime.SupportedDeviceTypes == null &&
                fallback.Any(device => device.Identifier == deviceTypeId));
    }
}

public record SimulatorRuntimeStorageGroup(
    string Key,
    string Name,
    IReadOnlyList<SimulatorRuntimeStorage> Members)
{
    public long KnownSizeBytes => Members.Sum(runtime => runtime.SizeBytes ?? 0);
    public bool HasUnknownSize => Members.Any(runtime => !runtime.SizeBytes.HasValue);
}

public static class SimulatorRuntimeGrouping
{
    public static IReadOnlyList<SimulatorRuntimeGroup> GroupAvailable(IEnumerable<SimulatorRuntime> runtimes) =>
        runtimes.Where(runtime => runtime.IsAvailable)
            .GroupBy(runtime => GetIdentity(runtime.Identifier, runtime.Platform, runtime.Version))
            .OrderBy(group => PlatformOrder(group.Key.Platform))
            .ThenByDescending(group => group.Key.Version)
            .ThenBy(group => group.Key.Key, StringComparer.Ordinal)
            .Select(group => new SimulatorRuntimeGroup(
                group.Key.Key, group.Key.Name, group.Key.Platform, group.Key.Version,
                group.OrderBy(runtime => runtime.Identifier, StringComparer.Ordinal).ToArray()))
            .ToArray();

    public static IReadOnlyList<SimulatorRuntimeStorageGroup> GroupStorage(IEnumerable<SimulatorRuntimeStorage> runtimes) =>
        runtimes.GroupBy(runtime => GetIdentity(runtime.Identifier, runtime.PlatformIdentifier, null,
                runtime.DeleteIdentifier))
            .OrderBy(group => PlatformOrder(group.Key.Platform))
            .ThenByDescending(group => group.Key.Version)
            .ThenBy(group => group.Key.Key, StringComparer.Ordinal)
            .Select(group => new SimulatorRuntimeStorageGroup(
                group.Key.Key, group.Key.Name,
                group.OrderBy(runtime => runtime.Build, StringComparer.Ordinal)
                    .ThenBy(runtime => runtime.DeleteIdentifier, StringComparer.Ordinal).ToArray()))
            .ToArray();

    private static RuntimeIdentity GetIdentity(string identifier, string? platform, string? version,
        string? uniqueIdentifier = null)
    {
        var match = Regex.Match(identifier,
            @"^com\.apple\.CoreSimulator\.SimRuntime\.(?<os>iOS|tvOS|watchOS|visionOS|xrOS|macOS)-(?<version>\d+(?:[-.]\d+)*)(?:-[A-Za-z].*)?$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var family = NormalizePlatform(platform) ??
            (match.Success ? NormalizePlatform(match.Groups["os"].Value) : null);
        var versionText = version ?? (match.Success ? match.Groups["version"].Value.Replace('-', '.') : null);
        if (family != null && Version.TryParse(versionText, out var parsed))
        {
            var normalized = new Version(parsed.Major, parsed.Minor,
                Math.Max(0, parsed.Build), Math.Max(0, parsed.Revision));
            var labelVersion = normalized.Revision != 0 ? normalized.ToString()
                : normalized.Build != 0 ? normalized.ToString(3) : normalized.ToString(2);
            return new($"{family}:{normalized}", $"{family} {labelVersion}", family, normalized);
        }

        return new($"unknown:{uniqueIdentifier ?? identifier}", identifier, "", new Version(0, 0));
    }

    private static string? NormalizePlatform(string? platform) => platform?.ToLowerInvariant() switch
    {
        "ios" or "com.apple.platform.iphonesimulator" or "com.apple.platform.iphoneos" => "iOS",
        "tvos" or "com.apple.platform.tvos" or "com.apple.platform.appletvos" or
            "com.apple.platform.tvsimulator" or "com.apple.platform.appletvsimulator" => "tvOS",
        "watchos" or "com.apple.platform.watchos" or "com.apple.platform.watchsimulator" => "watchOS",
        "visionos" or "xros" or "com.apple.platform.xros" or "com.apple.platform.xrsimulator" => "visionOS",
        "macos" or "com.apple.platform.macosx" => "macOS",
        _ => null
    };

    private static int PlatformOrder(string platform) => platform switch
    {
        "iOS" => 0,
        "watchOS" => 1,
        "tvOS" => 2,
        "visionOS" => 3,
        "macOS" => 4,
        _ => 5
    };

    private record RuntimeIdentity(string Key, string Name, string Platform, Version Version);
}

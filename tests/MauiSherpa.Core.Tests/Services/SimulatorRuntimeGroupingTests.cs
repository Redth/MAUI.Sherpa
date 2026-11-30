using FluentAssertions;
using MauiSherpa.Core.Interfaces;
using MauiSherpa.Core.Services;

namespace MauiSherpa.Core.Tests.Services;

public class SimulatorRuntimeGroupingTests
{
    private static readonly SimulatorDeviceType Iphone = new("iphone", "iPhone", "iPhone");
    private static readonly SimulatorDeviceType Duo = new("duo", "iPhone Duo", "iPhone");

    [Fact]
    public void GroupAvailable_CombinesDevicesAndResolvesTheirOriginalRuntimes()
    {
        var standard = Runtime("iOS-27-2", [Iphone]);
        var duo = Runtime("iOS-27-2-iPhone19-4", [Duo]);

        var group = SimulatorRuntimeGrouping.GroupAvailable([duo, standard]).Should().ContainSingle().Subject;

        group.Name.Should().Be("iOS 27.2");
        group.GetDeviceTypes([]).Should().Equal(Iphone, Duo);
        group.ResolveRuntime(Duo.Identifier, []).Should().BeSameAs(duo);
        group.ResolveRuntime(Iphone.Identifier, []).Should().BeSameAs(standard);
        group.ResolveRuntime("unsupported", []).Should().BeNull();
        group.ResolveRuntime(null, []).Should().BeNull();
    }

    [Fact]
    public void GroupAvailable_ExcludesUnavailableVariants()
    {
        var standard = Runtime("iOS-27-2", [Iphone]);
        var unavailable = Runtime("iOS-27-2-Duo", [Duo]) with { IsAvailable = false };

        var group = SimulatorRuntimeGrouping.GroupAvailable([standard, unavailable]).Single();

        group.Members.Should().Equal(standard);
        group.GetDeviceTypes([]).Should().Equal(Iphone);
        group.ResolveRuntime(Duo.Identifier, [Duo]).Should().BeNull();
    }

    [Fact]
    public void ResolveRuntime_PrefersExplicitSupportOverMissingMetadata()
    {
        var legacy = Runtime("iOS-27-2", null);
        var explicitSupport = Runtime("iOS-27-2-Duo", [Duo]);
        var group = SimulatorRuntimeGrouping.GroupAvailable([legacy, explicitSupport]).Single();

        group.ResolveRuntime(Duo.Identifier, [Iphone, Duo]).Should().BeSameAs(explicitSupport);
        group.ResolveRuntime(Iphone.Identifier, [Iphone, Duo]).Should().BeSameAs(legacy);
        group.ResolveRuntime("missing", [Iphone, Duo]).Should().BeNull();
    }

    [Fact]
    public void GroupAvailable_DoesNotTreatEmptyDeviceMetadataAsUnrestricted()
    {
        var group = SimulatorRuntimeGrouping.GroupAvailable([Runtime("iOS-27-2", [])]).Single();

        group.GetDeviceTypes([Iphone]).Should().BeEmpty();
        group.ResolveRuntime(Iphone.Identifier, [Iphone]).Should().BeNull();
    }

    [Fact]
    public void GroupAvailable_NormalizesPlatformsAndVersionsAndSortsNumerically()
    {
        var groups = SimulatorRuntimeGrouping.GroupAvailable([
            Runtime("iOS-27-2", [Iphone]),
            Runtime("iOS-27-2-Duo", [Duo]) with
                { Platform = "com.apple.platform.iphonesimulator", Version = "27.2.0" },
            Runtime("iOS-27-10", [Iphone]) with { Version = "27.10" },
            Runtime("tvOS-27-2", []) with { Platform = "tvOS" },
            Runtime("watchOS-27-2", []) with { Platform = null }
        ]);

        groups.Select(group => group.Name).Should().Equal("iOS 27.10", "iOS 27.2", "watchOS 27.2", "tvOS 27.2");
        groups.Single(group => group.Name == "iOS 27.2").Members.Should().HaveCount(2);
    }

    [Fact]
    public void GroupAvailable_ResolutionDoesNotDependOnInputOrder()
    {
        var standard = Runtime("iOS-27-2", [Iphone]);
        var variant = Runtime("iOS-27-2-Duo", [Iphone, Duo]);

        var first = SimulatorRuntimeGrouping.GroupAvailable([standard, variant]).Single();
        var reversed = SimulatorRuntimeGrouping.GroupAvailable([variant, standard]).Single();

        first.GetDeviceTypes([]).Should().Equal(Iphone, Duo);
        reversed.ResolveRuntime(Iphone.Identifier, []).Should().BeSameAs(first.ResolveRuntime(Iphone.Identifier, []));
    }

    [Fact]
    public void GroupStorage_GroupsVariantsWithoutLosingDeletionIdentityOrSizes()
    {
        var standard = Storage("iOS-27-2", "delete-standard", 100);
        var variant = Storage("iOS-27-2-iPhone19-4", "delete-duo", null) with { Deletable = false };
        var groups = SimulatorRuntimeGrouping.GroupStorage([
            standard, variant, Storage("iOS-27-1", "delete-older", 200),
            Storage("tvOS-27-2", "delete-tv", 300) with { PlatformIdentifier = "com.apple.platform.tvsimulator" }
        ]);

        var group = groups.First();
        group.Name.Should().Be("iOS 27.2");
        group.Members.Should().BeEquivalentTo([standard, variant]);
        group.Members.Select(runtime => runtime.DeleteIdentifier).Should().BeEquivalentTo("delete-standard", "delete-duo");
        group.KnownSizeBytes.Should().Be(100);
        group.HasUnknownSize.Should().BeTrue();
        group.Members.Single(runtime => runtime.DeleteIdentifier == "delete-duo").Deletable.Should().BeFalse();
        groups.Should().HaveCount(3);
    }

    [Fact]
    public void GroupStorage_UnknownIdentitiesRemainSeparate()
    {
        var groups = SimulatorRuntimeGrouping.GroupStorage([
            Storage("unrecognized", "delete-one", null),
            Storage("unrecognized", "delete-two", null)
        ]);

        groups.Should().HaveCount(2);
        groups.Should().OnlyContain(group => group.Members.Count == 1 && group.HasUnknownSize);
    }

    private static SimulatorRuntime Runtime(string suffix, IReadOnlyList<SimulatorDeviceType>? devices) =>
        new($"com.apple.CoreSimulator.SimRuntime.{suffix}", "iOS 27.2", "27.2", null, true, devices);

    private static SimulatorRuntimeStorage Storage(string suffix, string deleteId, long? size) =>
        new($"com.apple.CoreSimulator.SimRuntime.{suffix}", deleteId, "build",
            "com.apple.platform.iphonesimulator", "Ready", size, true, null, null);
}

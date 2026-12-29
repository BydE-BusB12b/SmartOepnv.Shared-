using SmartOepnv.Core.RoutePackage;
using Xunit;

namespace SmartOepnv.Core.Tests;

public class TrunkRoutesTests
{
    private const string Outbound = "A > B (Linie: 047/01, Fahrt: 1)";
    private const string Return = "B > A (Linie: 047/02, Fahrt: 2)";

    [Fact]
    public void OnePerDirectionAcrossCourses()
    {
        var trunks = new TrunkRoutes();
        Assert.True(trunks.Set(Outbound, "hin"));
        Assert.False(trunks.Set(Return, "hin"));
        Assert.True(trunks.Set(Return, "rueck"));
        Assert.False(trunks.Set("C (Linie: 47/03, Fahrt: 3)", "rueck"));
        Assert.True(trunks.Set("C (Linie: 48/03, Fahrt: 3)", "rueck"));
        Assert.True(trunks.Set(Outbound, null));
        Assert.True(trunks.Set(Return, "hin"));
        Assert.Null(trunks.Assigned(Return, "rueck"));
    }

    [Fact]
    public void PackageRoundTripAndRemoval()
    {
        var package = EditableRoutePackage.FromJson("""{"routes":["A > B (Linie: 047/01, Fahrt: 1)","B > A (Linie: 047/02, Fahrt: 2)"]}""");
        package.Trunks.Set(Outbound, "hin");
        package.Trunks.Set(Return, "rueck");
        var copy = EditableRoutePackage.FromJson(package.ToJson(rebuildEmbeddedMedia: false));
        Assert.Equal("hin", copy.Trunks.Get(Outbound));
        Assert.Equal("rueck", copy.Trunks.Get(Return));
        copy.Trunks.Set(Outbound, null);
        copy.Trunks.Set(Return, null);
        var cleared = EditableRoutePackage.FromJson(copy.ToJson(rebuildEmbeddedMedia: false));
        Assert.Null(cleared.Trunks.Get(Outbound));
        Assert.Null(cleared.Trunks.Get(Return));
    }
}
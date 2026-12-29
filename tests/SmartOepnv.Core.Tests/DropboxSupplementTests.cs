using System.Text;
using System.Text.Json.Nodes;
using SmartOepnv.Core.Dropbox;
using Xunit;

public class DropboxSupplementTests
{
    static byte[] Bytes(string json)=>Encoding.UTF8.GetBytes(json);
    static byte[] Time(string entries)=>Bytes("{\"type\":\"zeitwirtschaft\",\"updatedAtMs\":20,\"drivers\":{\"a\":{\"entries\":["+entries+"]}}}");
    const string Name="zeitwirtschaft_123.json";

    [Fact]
    public void MergesClosedShiftAndNewShiftOnce()
    {
        var old=Time("""{"id":"a"}""");
        var source=Time("""{"id":"a","endEpochMs":12},{"id":"b"}""");
        var target=Time("""{"id":"a"},{"id":"c"}""");
        var result=DropboxSupplementMerge.Merge(Name,source,target,old);
        var entries=JsonNode.Parse(result.Data!)!["drivers"]!["a"]!["entries"]!.AsArray();
        Assert.Equal(3,entries.Count);
        Assert.Equal(12,entries[0]!["endEpochMs"]!.GetValue<int>());
        Assert.Null(DropboxSupplementMerge.Merge(Name,source,result.Data,old).Data);
    }

    [Fact]
    public void ConflictsBlockEntireFile()
    {
        var src=Time("""{"id":"a","end":12},{"id":"b"}""");
        var dst=Time("""{"id":"a","end":13}""");
        var old=Time("""{"id":"a"}""");
        Assert.Null(DropboxSupplementMerge.Merge(Name,src,dst,old).Data);
        Assert.Null(DropboxSupplementMerge.Merge(Name,src,dst,null).Data);
        Assert.Null(DropboxSupplementMerge.Merge(Name,src,Time(""),old).Data);
        Assert.Null(DropboxSupplementMerge.Merge(Name,old,dst,old).Data);
    }

    [Fact]
    public void GpsIsChronologicalAndRepeatable()
    {
        var a=Bytes("""{"updatedAt":14,"days":[{"d":"20261229","p":[{"t":9},{"t":14}]}]}""");
        var b=Bytes("""{"updatedAt":10,"days":[{"d":"20261229","p":[{"t":9},{"t":10}]}]}""");
        var result=DropboxSupplementMerge.Merge("gps_trace_1.json",a,b,null);
        Assert.Equal(new[]{9,10,14},JsonNode.Parse(result.Data!)!["days"]![0]!["p"]!.AsArray().Select(p=>p!["t"]!.GetValue<int>()));
        Assert.Null(DropboxSupplementMerge.Merge("gps_trace_1.json",a,result.Data,null).Data);
    }

    [Theory]
    [InlineData("planer_routes.json")]
    [InlineData("routes_export.json")]
    [InlineData("kom_remote_destination_1.json")]
    [InlineData("voip_config_1.json")]
    [InlineData("../verkauf_1.json")]
    public void ProtectedFilesAreSkipped(string name)=>Assert.Equal("",DropboxSupplementMerge.Kind(name));

    [Fact]
    public void AlarmIsArchivedOnly()=>Assert.Equal("archive",DropboxSupplementMerge.Kind("soschat(123).json"));

    [Fact]
    public void SaleAndDefectKeepServerRecords()
    {
        foreach(var (name,kind,field) in new[]{("verkauf_2.json","verkauf","sales"),("maengelkarte.json","maengelkarte","entries")})
        {
            byte[] FileWith(string id)=>Bytes($$"""{"type":"{{kind}}","updatedAtMs":123,"{{field}}":[{"id":"{{id}}"}]}""");
            var result=DropboxSupplementMerge.Merge(name,FileWith("source"),FileWith("server"),null);
            Assert.Equal(2,JsonNode.Parse(result.Data!)![field]!.AsArray().Count);
            Assert.Null(DropboxSupplementMerge.Merge(name,FileWith("source"),result.Data,null).Data);
        }
    }

    [Fact]
    public void SalesResetBlocksImport()
    {
        var a=Bytes("""{"type":"verkauf","updatedAtMs":14,"periodResetAtMs":1,"sales":[{"id":"x"}]}""");
        var b=Bytes("""{"type":"verkauf","updatedAtMs":15,"periodResetAtMs":15,"sales":[]}""");
        Assert.Null(DropboxSupplementMerge.Merge("verkauf_1.json",a,b,null).Data);
    }
}

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using SmartOepnv.Core.Dropbox;
using Xunit;

public class BetriebTransferTests
{
    private sealed class Handler(Func<HttpRequestMessage,HttpResponseMessage> run) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage req,CancellationToken ct)
            => Task.FromResult(run(req));
    }

    [Theory]
    [InlineData(true,false)]
    [InlineData(true,true)]
    [InlineData(false,false)]
    public async Task Provision(bool migrate,bool changed)
    {
        var temp=Directory.CreateTempSubdirectory("migration");
        try
        {
            var store=new DropboxSettingsStore(temp.FullName);
            store.Save(new DropboxSettings {FolderPath="/Firma",AccessToken="source",RefreshToken="refresh"});
            var key=new string('a',64);
            int snapshots=0;
            bool cancelled=false,finished=false;
            var paths=new List<string>();
            HttpResponseMessage Result(object data)=>new(HttpStatusCode.OK){Content=JsonContent.Create(data)};
            var source=new Handler(req=>{
                Assert.True(migrate);
                Assert.Equal("source",req.Headers.Authorization!.Parameter);
                Assert.EndsWith("dropboxapi.com",req.RequestUri!.Host);
                if (req.RequestUri.AbsolutePath.EndsWith("/download")) return Result(new {a=1});
                if (req.RequestUri.AbsolutePath.EndsWith("/continue"))
                {
                    var item=new Dictionary<string,string> {[".tag"]="file",["path_display"]="/Firma/Teil/ä.json",
                        ["rev"]=changed && snapshots>1?"rev2":"rev1",["content_hash"]=new string('a',64),["server_modified"]="2026-01-03T00:00:00Z"};
                    return Result(new {entries=new[]{item},has_more=false});
                }
                snapshots++;
                var dir=new Dictionary<string,string> {[".tag"]="folder",["path_display"]="/Firma/Teil"};
                var root=new Dictionary<string,string> {[".tag"]="folder",["path_display"]="/Firma"};
                return Result(new {entries=new[]{root,dir},has_more=true,cursor="next"});
            });
            var target=new Handler(req=>{
                Assert.Equal(key,req.Headers.Authorization!.Parameter);
                Assert.Equal("test.invalid",req.RequestUri!.Host);
                string op=req.RequestUri.AbsolutePath.Split('/')[3];
                if (op=="start") return Result(new {existing=false,id=Guid.NewGuid().ToString("N")});
                if (op=="item")
                {
                    paths.Add(Uri.UnescapeDataString(req.Headers.GetValues("X-Relative-Path").Single()));
                    return Result(new {hash=req.Headers.GetValues("X-Content-Hash").Single()});
                }
                if (op=="cancel") {cancelled=true;return Result(new{});}
                Assert.Equal("finish",op);
                finished=true;
                return Result(new {key});
            });
            var client=new DropboxApiClient(store,source,target);
            var task=client.PrepareServerAsync("https://test.invalid",key,"/Firma",migrate,new Progress<string>(),default);
            if (changed) await Assert.ThrowsAsync<InvalidOperationException>(async ()=>await task);
            else Assert.Equal(migrate?1:2,(await task).Files);
            Assert.Equal(changed,cancelled);
            Assert.NotEqual(changed,finished);
            Assert.Equal(migrate?2:0,snapshots);
            Assert.Contains(migrate?"Teil/ä.json":"planer_workspace.json",paths);
            Assert.Contains(migrate?"Teil":"planer_session.json",paths);
            Assert.False(store.Load().UseServer);
        }
        finally {temp.Delete(true);}
    }
}

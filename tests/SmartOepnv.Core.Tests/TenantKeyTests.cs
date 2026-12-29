using SmartOepnv.Core.Dropbox;
using Xunit;

public class TenantKeyTests
{
    [Theory]
    [InlineData("main","wrong.invalid",false,"Serveradresse")]
    [InlineData("../other","example.invalid",false,"Serveradresse")]
    [InlineData("main","example.invalid",true,"Vollkopie")]
    [InlineData("0123456789abcdef0123456789abcdef","example.invalid",true,"Vollkopie")]
    public async Task RestrictedKeysCannotProvisionOrSwitchOrigin(string id,string host,bool migrate,string message)
    {
        var client=new DropboxApiClient(new DropboxSettingsStore(new DropboxSettings{FolderPath="/demo"}));
        var key=$"betrieb:{id}:{host}:{new string('x',64)}";
        var error=await Assert.ThrowsAsync<InvalidOperationException>(()=>client.PrepareServerAsync(
            "https://example.invalid",key,"/demo",migrate,new Progress<string>(),CancellationToken.None));
        Assert.Contains(message,error.Message);
    }
}

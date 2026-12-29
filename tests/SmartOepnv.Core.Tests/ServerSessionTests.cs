using SmartOepnv.Core.Dropbox;
using SmartOepnv.Core.Session;
using Xunit;

public class ServerSessionTests
{
    [Fact]
    public async Task MissingServerCredentialsMustNotFallBackToLocalDropbox()
    {
        var temp = Directory.CreateTempSubdirectory("session-test");
        try
        {
            var store = new DropboxSettingsStore(temp.FullName);
            store.Save(new DropboxSettings { FolderPath="/Test", UseServer=true });
            var session = new PlanerSessionDropboxService(new DropboxApiClient(store));
            await Assert.ThrowsAsync<InvalidOperationException>(() => session.LoadAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                session.SaveAsync(PlanerSessionDropboxService.CreateAvailableDocument()));
        }
        finally { temp.Delete(true); }
    }
}

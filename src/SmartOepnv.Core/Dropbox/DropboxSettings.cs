namespace SmartOepnv.Core.Dropbox;

public sealed class DropboxSettings
{
    public string AppKey { get; set; } = DropboxConstants.DefaultAppKey;
    public string AppSecret { get; set; } = DropboxConstants.DefaultAppSecret;
    public string FolderPath { get; set; } = DropboxConstants.DefaultFolderPath;
    public string? DropboxUrl { get; set; }
    public string? AccessToken { get; set; }
    public string? RefreshToken { get; set; }
    public string? ConnectedAccountName { get; set; }
    public string? ConnectedAccountEmail { get; set; }

    public string? PreviousDropboxFolder { get; set; }
    public string? PairedServerFolder { get; set; }
    public bool UseServer { get; set; }
    public string ServerUrl { get; set; } = "";
    public string ServerKey { get; set; } = "";
    public bool IsConnected => UseServer
        ? !string.IsNullOrWhiteSpace(ServerKey) && !string.IsNullOrWhiteSpace(ServerUrl)
        : !string.IsNullOrWhiteSpace(AccessToken) && !string.IsNullOrWhiteSpace(RefreshToken);
}

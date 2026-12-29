namespace SmartOepnv.AppShared.Views;

public partial class MessageSendView
{
    public MessageSendView()
    {
        InitializeComponent();
        Loaded+=(_,_)=>Delivery.Visibility=SmartOepnv.Core.AppServices.Dropbox.Settings.UseServer?System.Windows.Visibility.Visible:System.Windows.Visibility.Collapsed;
        Delivery.Click+=(_,_)=>DispatchStatusWindow.Open(this);
    }
}

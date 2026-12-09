namespace DownloadManager.App;

public partial class MainPage : ContentPage
{
	public MainPage()
	{
		InitializeComponent();
		DesktopActions.ConfigureWebView(blazorWebView);
	}
}

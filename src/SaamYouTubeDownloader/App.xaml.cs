using System.Windows;
using SaamYouTubeDownloader.Services;

namespace SaamYouTubeDownloader;

public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        UpdateService.CleanupOldUpdateAsync();

        DispatcherUnhandledException += (_, args) =>
        {
            MessageBox.Show(
                $"예상치 못한 오류가 발생했습니다:\n{args.Exception.Message}",
                "오류",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };
    }
}

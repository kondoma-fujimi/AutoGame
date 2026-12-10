using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using System.Windows;

namespace CodeNavigation.Desktop;

public partial class App : Application
{
    private WebApplication? _webApplication;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        try
        {
            _webApplication = CodeNavigation.Program.CreateWebApplication([]);
            _webApplication.Urls.Clear();
            _webApplication.Urls.Add("http://127.0.0.1:0");
            await _webApplication.StartAsync();

            var server = _webApplication.Services.GetRequiredService<IServer>();
            var address = server.Features.Get<IServerAddressesFeature>()?.Addresses.FirstOrDefault();
            if (address is null)
            {
                throw new InvalidOperationException("The local Blazor server did not publish an address.");
            }

            var window = new MainWindow(new Uri(address));
            MainWindow = window;
            window.Show();
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                $"CodeNavigation を起動できませんでした。\n\n{exception.Message}",
                "CodeNavigation",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override async void OnExit(ExitEventArgs e)
    {
        if (_webApplication is not null)
        {
            await _webApplication.StopAsync();
            await _webApplication.DisposeAsync();
        }

        base.OnExit(e);
    }
}

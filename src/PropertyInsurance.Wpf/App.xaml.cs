using System.Windows;
using PropertyInsurance.Core;
using PropertyInsurance.Core.Database;

namespace PropertyInsurance.Wpf;

public partial class App : Application
{
    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var services = new PropertyInsuranceServices(DatabaseOptions.FromEnvironment());
            await services.Initializer.InitializeAsync();
            await services.Seeder.SeedIfEmptyAsync();
            var window = new MainWindow(services);
            MainWindow = window;
            window.Show();
        }
        catch (Exception exception)
        {
            MessageBox.Show(
                $"The local application could not start.\n\n{exception.Message}",
                "Property Insurance Demo",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
        }
    }
}


using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using Universal_x86_Tuning_Utility.Properties;
using Wpf.Ui;

namespace Universal_x86_Tuning_Utility.Services
{
    public class ApplicationHostService : IHostedService
    {
        private readonly IServiceProvider _serviceProvider;

        public ApplicationHostService(IServiceProvider serviceProvider)
        {
            _serviceProvider = serviceProvider;
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (Application.Current.Windows.OfType<Views.Windows.MainWindow>().Any())
                return Task.CompletedTask;

            var window = _serviceProvider.GetRequiredService<INavigationWindow>();
            window.ShowWindow();

            if (!Settings.Default.OpenGamesOnStartup || !window.Navigate(typeof(Views.Pages.Games)))
                window.Navigate(typeof(Views.Pages.DashboardPage));

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

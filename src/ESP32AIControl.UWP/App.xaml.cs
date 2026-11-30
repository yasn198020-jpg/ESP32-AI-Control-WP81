using System;
using Windows.ApplicationModel.Activation;
using Windows.Storage;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;

namespace ESP32AIControl.UWP
{
    sealed partial class App : Application
    {
        private const string StartupErrorKey = "wp10_last_startup_exception";

        public App()
        {
            InitializeComponent();
            UnhandledException += App_UnhandledException;
            Suspending += OnSuspending;
            Resuming += OnResuming;
        }

        protected override async void OnLaunched(LaunchActivatedEventArgs e)
        {
            string previousError = null;
            try
            {
                object saved;
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue(StartupErrorKey, out saved))
                {
                    previousError = Convert.ToString(saved);
                    ApplicationData.Current.LocalSettings.Values.Remove(StartupErrorKey);
                }
            }
            catch { }

            if (!String.IsNullOrWhiteSpace(previousError))
                await ShowStartupErrorAsync("Предыдущий запуск завершился с ошибкой:", previousError);

            var frame = Window.Current.Content as Frame;
            if (frame == null)
            {
                frame = new Frame();
                Window.Current.Content = frame;
            }

            try
            {
                if (frame.Content == null)
                    frame.Navigate(typeof(MainPage), e.Arguments);

                Window.Current.Activate();
            }
            catch (Exception ex)
            {
                SaveStartupError(ex);
                await ShowStartupErrorAsync("Не удалось открыть главный экран:", ex.ToString());
            }
        }

        private void App_UnhandledException(object sender, Windows.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            SaveStartupError(e.Exception);
            e.Handled = true;
            var ignored = Window.Current.Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
                await ShowStartupErrorAsync("Критическая ошибка приложения:", e.Exception.ToString()));
        }

        private static void SaveStartupError(Exception exception)
        {
            try
            {
                ApplicationData.Current.LocalSettings.Values[StartupErrorKey] =
                    DateTimeOffset.Now.ToString("O") + Environment.NewLine +
                    (exception == null ? "Unknown exception" : exception.ToString());
            }
            catch { }
        }

        private static async System.Threading.Tasks.Task ShowStartupErrorAsync(string title, string details)
        {
            try
            {
                var dialog = new ContentDialog
                {
                    Title = title,
                    Content = new ScrollViewer
                    {
                        MaxHeight = 360,
                        Content = new TextBlock
                        {
                            Text = details ?? "Нет подробностей.",
                            TextWrapping = Windows.UI.Xaml.TextWrapping.Wrap
                        }
                    },
                    PrimaryButtonText = "Закрыть"
                };
                await dialog.ShowAsync();
            }
            catch { }
        }

        private async void OnSuspending(object sender, Windows.ApplicationModel.SuspendingEventArgs e)
        {
            var deferral = e.SuspendingOperation.GetDeferral();
            try
            {
                var frame = Window.Current.Content as Frame;
                var page = frame == null ? null : frame.Content as MainPage;
                if (page != null) await page.OnAppSuspendingAsync();
            }
            catch (Exception ex)
            {
                ESP32AIControl.UWP.Core.Marfa.MarfaCoreDiagnostics.Log("App suspension cleanup failed: " + ex.Message);
            }
            finally
            {
                deferral.Complete();
            }
        }

        private void OnResuming(object sender, object e)
        {
            var frame = Window.Current.Content as Frame;
            var page = frame == null ? null : frame.Content as MainPage;
            if (page != null) page.OnAppResuming();
        }
    }
}

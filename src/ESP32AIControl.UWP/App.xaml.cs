using System;
using System.Linq;
using Windows.ApplicationModel.Activation;
using Windows.Storage;
using Windows.UI.Core;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI;

namespace ESP32AIControl.UWP
{
    sealed partial class App : Application
    {
        private const string StartupErrorKey = "wp10_last_startup_exception";
        private static TextBlock _startupStageText;
        private static Border _startupOverlay;
        private static int _startupStageNumber;

        public App()
        {
            InitializeComponent();
            UnhandledException += App_UnhandledException;
            Suspending += OnSuspending;
            Resuming += OnResuming;
        }

        public static void SetStartupStage(string description)
        {
            _startupStageNumber++;
            string message = _startupStageNumber.ToString() + ". " + (description ?? "Загрузка");
            try
            {
                ApplicationData.Current.LocalSettings.Values["wp10_last_startup_stage"] =
                    DateTimeOffset.Now.ToString("O") + " | " + message;
            }
            catch { }

            var text = _startupStageText;
            if (text != null)
            {
                text.Text = message;
                text.Visibility = Visibility.Visible;
            }
        }

        public static void CompleteStartup()
        {
            try
            {
                ApplicationData.Current.LocalSettings.Values["wp10_last_startup_stage"] =
                    DateTimeOffset.Now.ToString("O") + " | Загрузка завершена";
            }
            catch { }
            if (_startupOverlay != null) _startupOverlay.Visibility = Visibility.Collapsed;
        }

        private static Frame GetMainFrame()
        {
            var root = Window.Current.Content as Grid;
            return root == null ? Window.Current.Content as Frame :
                root.Children.OfType<Frame>().FirstOrDefault();
        }

        protected override async void OnLaunched(LaunchActivatedEventArgs e)
        {
            SetStartupStage("Подготовка окна приложения");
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

            try
            {
                var root = new Grid();
                var frame = new Frame();
                root.Children.Add(frame);

                var overlay = new Border
                {
                    Background = new SolidColorBrush(Color.FromArgb(255, 18, 20, 27)),
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Stretch
                };
                var panel = new StackPanel
                {
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(24)
                };
                panel.Children.Add(new TextBlock
                {
                    Text = "ESP32-AI-Control",
                    FontSize = AndroidDp.ToSp(24, AndroidDp.TextScaleCompatibility),
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Colors.White),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 0, 0, 24)
                });
                _startupStageText = new TextBlock
                {
                    Text = "Подготовка запуска…",
                    FontSize = AndroidDp.ToSp(18, AndroidDp.TextScaleCompatibility),
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 190, 195, 210)),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextAlignment = TextAlignment.Center
                };
                panel.Children.Add(_startupStageText);
                overlay.Child = panel;
                root.Children.Add(overlay);
                _startupOverlay = overlay;

                Window.Current.Content = root;
                Window.Current.Activate();
                SetStartupStage("Ожидание отображения экрана загрузки");
                await System.Threading.Tasks.Task.Delay(250);

                SetStartupStage("Создание главного экрана");
                if (frame.Content == null)
                    frame.Navigate(typeof(MainPage), e.Arguments);
            }
            catch (Exception ex)
            {
                SaveStartupError(ex);
                SetStartupStage("ОШИБКА: " + ex.GetType().Name + " — " + ex.Message);
                await ShowStartupErrorAsync("Не удалось открыть главный экран:", ex.ToString());
            }
        }

        private void App_UnhandledException(object sender, Windows.UI.Xaml.UnhandledExceptionEventArgs e)
        {
            SaveStartupError(e.Exception);
            SetStartupStage("КРИТИЧЕСКАЯ ОШИБКА: " + e.Exception.Message);
            e.Handled = true;
            var dispatcher = Window.Current == null ? null : Window.Current.Dispatcher;
            if (dispatcher != null)
            {
                var ignored = dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
                    await ShowStartupErrorAsync("Критическая ошибка приложения:", e.Exception.ToString()));
            }
        }

        private static void SaveStartupError(Exception exception)
        {
            try
            {
                // LocalSettings limits a single value to roughly 8 KB.
                // Keep the diagnostic comfortably below that limit (UTF-16).
                string details = exception == null ? "Unknown exception" : exception.ToString();
                const int maxDetailsLength = 2800;
                if (details.Length > maxDetailsLength)
                    details = details.Substring(0, maxDetailsLength) + Environment.NewLine +
                        "[Остальная часть стека обрезана: ограничение размера LocalSettings]";
                string value = DateTimeOffset.Now.ToString("O") + Environment.NewLine + details;
                ApplicationData.Current.LocalSettings.Values[StartupErrorKey] = value;
            }
            catch
            {
                // Diagnostics must never cause a second exception during crash handling.
            }
        }

        public static async System.Threading.Tasks.Task ReportStartupFailureAsync(Exception exception)
        {
            SaveStartupError(exception);
            SetStartupStage("ОШИБКА ИНИЦИАЛИЗАЦИИ: " +
                (exception == null ? "неизвестная ошибка" : exception.GetType().Name + " — " + exception.Message));
            await ShowStartupErrorAsync("Не удалось завершить запуск приложения:", exception == null ? null : exception.ToString());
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
                var frame = GetMainFrame();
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

        private async void OnResuming(object sender, object e)
        {
            var frame = GetMainFrame();
            var page = frame == null ? null : frame.Content as MainPage;
            if (page != null) await page.OnAppResumingAsync();
        }
    }
}
using System;
using Windows.ApplicationModel;
using Windows.ApplicationModel.Activation;
using Windows.UI.Xaml;

namespace ESP32AIControl.WP81
{
    public sealed partial class App : Application
    {
        public App()
        {
            this.InitializeComponent();
            this.Resuming += App_Resuming;
            this.Suspending += App_Suspending;
        }

        private void App_Resuming(object sender, object e)
        {
            var rootFrame = Window.Current.Content as Windows.UI.Xaml.Controls.Frame;
            var page = rootFrame == null ? null : rootFrame.Content as MainPage;
            if (page != null)
                page.OnApplicationResuming();
        }

        private async void App_Suspending(object sender, SuspendingEventArgs e)
        {
            var deferral = e.SuspendingOperation.GetDeferral();
            try
            {
                var rootFrame = Window.Current.Content as Windows.UI.Xaml.Controls.Frame;
                var page = rootFrame == null ? null : rootFrame.Content as MainPage;
                if (page != null)
                    await page.FlushHistoryAsync();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine("History flush during suspension failed: " + ex.Message);
            }
            finally
            {
                deferral.Complete();
            }
        }

        protected override void OnLaunched(LaunchActivatedEventArgs e)
        {
            var rootFrame = Window.Current.Content as Windows.UI.Xaml.Controls.Frame;
            if (rootFrame == null)
            {
                rootFrame = new Windows.UI.Xaml.Controls.Frame();
                Window.Current.Content = rootFrame;
            }

            if (rootFrame.Content == null)
            {
                rootFrame.Navigate(typeof(MainPage));
            }

            Window.Current.Activate();
        }

        protected override void OnActivated(IActivatedEventArgs args)
        {
            base.OnActivated(args);

            var rootFrame = Window.Current.Content as Windows.UI.Xaml.Controls.Frame;
            if (rootFrame == null)
            {
                rootFrame = new Windows.UI.Xaml.Controls.Frame();
                Window.Current.Content = rootFrame;
                rootFrame.Navigate(typeof(MainPage));
            }

            var page = rootFrame.Content as MainPage;
            if (page == null)
            {
                rootFrame.Navigate(typeof(MainPage));
                page = rootFrame.Content as MainPage;
            }

            var fileOpenArgs = args as FileOpenPickerContinuationEventArgs;
            if (fileOpenArgs != null)
                page.ContinueScenarioImport(fileOpenArgs);

            var fileSaveArgs = args as FileSavePickerContinuationEventArgs;
            if (fileSaveArgs != null)
                page.ContinueCompareCsvExport(fileSaveArgs);

            Window.Current.Activate();
        }
    }
}

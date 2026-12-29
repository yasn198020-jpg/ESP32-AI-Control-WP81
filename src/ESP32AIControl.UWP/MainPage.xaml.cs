using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Threading.Tasks;
using System.Text;
using System.Globalization;
using System.Runtime.CompilerServices;
using Newtonsoft.Json;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.Storage;
using Windows.UI.Core;
using Windows.Media.SpeechRecognition;
using Windows.Media.SpeechSynthesis;
using ESP32AIControl.UWP.Core.Marfa;
using Windows.UI.Xaml.Shapes;
using Windows.UI.Notifications;

namespace ESP32AIControl.UWP
{
    public sealed partial class MainPage : Page
    {
        private bool _menuOpen;
        private bool _initializationStarted;
        private double _uiScale = 1.0;
        // Keep the scale editor itself fixed-size so its controls remain usable while changing scale.
        private FrameworkElement _scaleEditorPanel;
        private double _responsiveScale = 1.0;
        private AndroidLikeDimensions _androidDimensions;
        private Canvas _historyChart;
        private ScrollViewer _historyChartScroll;
        private string _expandedHistoryGraphId;
        private bool _historySettingsExpanded;
        private bool _historyInventoryWasEmpty;
        private bool _historyCompositeRefreshRunning;
        private string _historyInventoryFingerprint = "";
        private DispatcherTimer _historyCompositeRefreshTimer;
        private readonly List<Func<Task>> _historyCompositeRefreshCallbacks = new List<Func<Task>>();
        private sealed class HistoryCompositeMember
        {
            public string DeviceId { get; set; }
            public string WidgetId { get; set; }
            public int YAxisGroup { get; set; }
        }
        private sealed class HistoryCompositeGraph
        {
            public string Id { get; set; }
            public string Title { get; set; }
            public List<HistoryCompositeMember> Members { get; set; }
            public long ClearedBefore { get; set; }
            public HistoryCompositeGraph()
            {
                Id = Guid.NewGuid().ToString("N");
                Title = "График";
                Members = new List<HistoryCompositeMember>();
            }
        }
        private sealed class HistoryCompositeSeries
        {
            public string Label { get; set; }
            public string Unit { get; set; }
            public Color Color { get; set; }
            public int YAxisGroup { get; set; }
            public bool IsOnline { get; set; }
            public IList<HistoryPoint> Points { get; set; }
            public IList<HistoryOfflineInterval> OfflineIntervals { get; set; }
        }
        private sealed class HistoryViewportState
        {
            public double Zoom = 1.0;
            public long PanOffsetMs;
            public long SelectedTime;
        }
        private readonly Dictionary<string, HistoryViewportState> _historyViewportStates =
            new Dictionary<string, HistoryViewportState>(StringComparer.Ordinal);
        private readonly Dictionary<string, bool> _historyDeviceOnlineStates =
            new Dictionary<string, bool>(StringComparer.Ordinal);
        // LastUpdated values already present in the restored snapshot are historical
        // cache, not fresh MQTT measurements. Track a baseline per profile/device/widget.
        private readonly Dictionary<string, long> _historyWidgetLastProcessed =
            new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly ConditionalWeakTable<FrameworkElement, FontSizeBaseline> _textSizeBaselines =
            new ConditionalWeakTable<FrameworkElement, FontSizeBaseline>();
        private readonly ConditionalWeakTable<FrameworkElement, ResponsiveLayoutBaseline> _responsiveBaselines =
            new ConditionalWeakTable<FrameworkElement, ResponsiveLayoutBaseline>();
        private readonly ConditionalWeakTable<FrameworkElement, object> _androidStyledElements =
            new ConditionalWeakTable<FrameworkElement, object>();
        private DependencyObject _lastThemedDashboardRoot;
        private int _lastThemedDashboardChildCount = -1;
        private bool _applyingDashboardTheme;
        private readonly ConditionalWeakTable<RowDefinition, GridLengthBaseline> _rowLengthBaselines =
            new ConditionalWeakTable<RowDefinition, GridLengthBaseline>();
        private readonly ConditionalWeakTable<ColumnDefinition, GridLengthBaseline> _columnLengthBaselines =
            new ConditionalWeakTable<ColumnDefinition, GridLengthBaseline>();

        private sealed class FontSizeBaseline
        {
            public double Value;
            public FontSizeBaseline(double value) { Value = value; }
        }

        private sealed class GridLengthBaseline
        {
            public GridLength Value;
            public GridLengthBaseline(GridLength value) { Value = value; }
        }

        private sealed class ResponsiveLayoutBaseline
        {
            public Thickness Margin;
            public Thickness? Padding;
            public Thickness? BorderThickness;
            public CornerRadius? CornerRadius;
            public double Width, Height, MinWidth, MinHeight, MaxWidth, MaxHeight;
            public ResponsiveLayoutBaseline(FrameworkElement element)
            {
                Margin = element.Margin;
                var control = element as Control;
                if (control != null) Padding = control.Padding;
                var border = element as Border;
                if (border != null) { BorderThickness = border.BorderThickness; CornerRadius = border.CornerRadius; }
                Width = element.Width; Height = element.Height;
                MinWidth = element.MinWidth; MinHeight = element.MinHeight;
                MaxWidth = element.MaxWidth; MaxHeight = element.MaxHeight;
            }
        }

        private sealed class MqttProfileModel
        {
            public string Id { get; set; }
            public string Name { get; set; }
            public string Host { get; set; }
            public string Port { get; set; }
            public string Prefix { get; set; }
            public string Username { get; set; }
            public string Password { get; set; }
            public bool UseTls { get; set; }

            public MqttProfileModel()
            {
                Id = Guid.NewGuid().ToString("N");
                Name = "Новый профиль";
                Host = "";
                Port = "1883";
                Prefix = "IoTManager";
                Username = "";
                Password = "";
                UseTls = false;
            }
        }

        private const string MqttProfilesFileName = "mqtt-profiles.json";
        private const string SelectedMqttProfileKey = "mqtt_selected_profile_id";
        private const string ActiveMqttProfileKey = "mqtt_active_profile_id";
        // Marfa runtime state shared by recognition, confirmation and settings flows.
        private TextBlock _marfaOutput;
        private bool _marfaAwaitingVoiceConfirmation;
        private bool? _marfaVoiceConfirmation;
        private ContentDialog _marfaActiveDialog;
        private bool _marfaWasListeningBeforeSuspend;
        private double _marfaSpeechRate = 1.0;
        private double _marfaSpeechPitch = 1.0;
        private string _marfaVoiceId = "";
        private string _marfaVoicePreset = "custom";
        private string _editingMarfaScenarioId;
        private readonly DashboardSnapshot _dashboardSnapshot = new DashboardSnapshot();
        private DashboardRenderer _dashboardRenderer;
        private Button _selectedNavigation;
        private UpdateManifest _pendingUpdateManifest;
        private readonly MqttDeviceService _mqtt = new MqttDeviceService();
        private readonly UdpDiscoveryService _udpDiscovery = new UdpDiscoveryService();
        private readonly AppDiagnosticsStore _diagnostics = new AppDiagnosticsStore();
        private readonly DispatcherTimer _udpPruneTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(10) };
        private readonly DispatcherTimer _dashboardRenderTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(180) };
        private readonly DispatcherTimer _dashboardAgeRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private string _udpDiagnostic = "UDP-приёмник ещё не запускался.";
        private TextBlock _udpDiagnosticLabel;
        private readonly HistoryStore _historyStore = new HistoryStore();
        private readonly HistorySyncService _historySync;
        private readonly DelayedCommandStore _delayedCommandStore = new DelayedCommandStore();
        private readonly ScenarioAutomationStore _scenarioStore = new ScenarioAutomationStore();
        private int _scenarioHubMode = 0;
        private readonly System.Threading.SemaphoreSlim _scenarioExecutionSemaphore = new System.Threading.SemaphoreSlim(1, 1);
        private readonly Dictionary<string, System.Threading.CancellationTokenSource> _scenarioVerificationTasks =
            new Dictionary<string, System.Threading.CancellationTokenSource>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _scenarioVerificationBaselines =
            new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly StoredDeviceScenarioStore _marfaScenarioStore = new StoredDeviceScenarioStore();
        private StoredScenarioMonitor _marfaScenarioMonitor;
        private MarfaCommandEngine _marfaCommandEngine;
        private SpeechRecognizer _marfaRecognizer;
        private int _marfaStartRequests;
        private readonly System.Threading.SemaphoreSlim _marfaStartSemaphore = new System.Threading.SemaphoreSlim(1, 1);
        private readonly System.Threading.SemaphoreSlim _marfaResultSemaphore = new System.Threading.SemaphoreSlim(1, 1);
        private readonly System.Threading.SemaphoreSlim _marfaTtsSemaphore = new System.Threading.SemaphoreSlim(1, 1);
        private readonly System.Threading.SemaphoreSlim _marfaOneShotSemaphore = new System.Threading.SemaphoreSlim(1, 1);
        private SpeechSynthesizer _marfaSynthesizer;
        private MediaElement _marfaAudio;
        private DateTimeOffset _marfaWakeUntil = DateTimeOffset.MinValue;
        // Latch speech that began before the 10/15-second follow-up deadline,
        // even if the recognizer returns its final phrase after that deadline.
        private int _marfaWakeCaptureStarted;
        private bool _marfaProcessing;
        private bool _marfaFollowUpPending;
        private bool _marfaSpeaking;
        private int _marfaSpeechGeneration;
        private bool _marfaSpeechPaused;
        private bool _marfaOneShotCapture;
        private Windows.Foundation.IAsyncOperation<SpeechRecognitionResult> _marfaOneShotOperation;
        private TaskCompletionSource<bool> _marfaSpeechPlaybackCompletion;
        private readonly DispatcherTimer _delayedCommandTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly DispatcherTimer _pendingCommandUiTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private bool _pendingCommandUiTimerHooked;
        private bool _delayedCommandTickRunning;
        private readonly HashSet<string> _delayedCommandsInFlight = new HashSet<string>();
        // Prevent a second send in this app session if the device accepted a
        // command but persisting its queue removal failed.
        private readonly HashSet<string> _delayedCommandsCompletedButNotRemoved = new HashSet<string>();
        private bool _isSuspended;
        private int _marfaCommandSequenceGeneration;
        private int _lifecycleGeneration;
        private bool _marfaConfirmationIsSmartRule;
        private bool _marfaConfirmationAllowsRefinement;
        private LocalCommandAction? _marfaLastNaturalAction;
        private string _marfaVoiceConfirmationRefinement;
        private LocalCommandResult _marfaPendingSmartRule;
        private bool _marfaPendingSmartRuleResumeRunning;
        private const string MarfaPendingSmartRuleKey = "marfa_pending_smart_rule_json";

        public event EventHandler<DeviceCommandRequestedEventArgs> DeviceCommandRequested;

        public MainPage()
        {
            App.SetStartupStage("Инициализация разметки главного экрана");
            InitializeComponent();
            _historySync = new HistorySyncService(_mqtt, _historyStore);

            // Establish the Android dp/sp contract before the page can be
            // presented. The constructor runs before the first XAML frame;
            // waiting for Loaded would allow the unscaled layout to flash.
            RestoreSavedUiScale();
            _responsiveScale = AndroidDp.DensityScale;

            // XAML root rows are deliberately excluded from the generic tree
            // scaler, so calculate their Android dp sizes from the active view
            // before the first layout pass as well.
            var initialBounds = Window.Current.Bounds;
            if (initialBounds.Width > 0 && initialBounds.Height > 0)
            {
                bool initialLandscape = AndroidLikeDimensions.GetIsLandscape(
                    initialBounds.Width, initialBounds.Height);
                _androidDimensions = AndroidLikeDimensions.Calculate(
                    initialBounds.Height, _responsiveScale, initialLandscape);
                AppBarRow.Height = new GridLength(AndroidDp.ToView(_androidDimensions.HeaderHeightDp));
                BottomNavigationRow.Height = new GridLength(AndroidDp.ToView(_androidDimensions.NavigationBarHeightDp));
                SideMenu.Width = Math.Min(AndroidDp.ToView(200), initialBounds.Width * 0.90);
                // Keep the bottom navigation visible on desktop and mobile alike.
                BottomNavigation.Visibility = Visibility.Visible;
            }

            ApplyTextScaleToTree(this);
            ApplyBottomNavigationTextScale();
            ApplyMenuButtonMetrics();

            AttachMenuDismissHandlers();
            SizeChanged += MainPage_SizeChanged;
            DashboardHost.SizeChanged += DashboardHost_SizeChanged;
            DashboardHost.LayoutUpdated += DashboardHost_LayoutUpdated;
            _dashboardAgeRefreshTimer.Tick += (sender, args) =>
            {
                if (PageTitle.Text != "Главная" || _dashboardRenderer == null ||
                    !_dashboardRenderer.ShowLastUpdated)
                {
                    _dashboardAgeRefreshTimer.Stop();
                    return;
                }
                _dashboardRenderer.RefreshLastUpdatedAges();
            };
            Loaded += async (sender, args) =>
            {
                // Loaded may be raised again when the page is reattached. Do not
                // start network services, timers or subscriptions twice.
                if (_initializationStarted) return;
                _initializationStarted = true;
                try
                {
                    await InitializePageAsync();
                    App.SetStartupStage("Первичная отрисовка интерфейса");
                    await System.Threading.Tasks.Task.Yield();
                    ApplyTextScaleToTree(this);
                    ApplyBottomNavigationTextScale();
                    ApplyMenuButtonMetrics();
                    if ((IsMarfaAutoStartEnabled() || _marfaPendingSmartRule != null) && _marfaRecognizer == null)
                    {
                        App.SetStartupStage("Автозапуск голосового помощника Марфа");
                        await System.Threading.Tasks.Task.Yield();
                        try
                        {
                            await StartMarfaContinuousAsync(_marfaOutput);
                            if (_marfaPendingSmartRule != null)
                                await ResumePendingMarfaSmartRuleAsync(_marfaOutput);
                        }
                        catch (Exception ex) { MarfaCoreDiagnostics.Log("MARFA auto-start/recovery failed: " + ex.Message); }
                    }
                    App.SetStartupStage("Запуск завершён — интерфейс готов");
                    App.CompleteStartup();
                }
                catch (Exception ex)
                {
                    await App.ReportStartupFailureAsync(ex);
                }
            };
        }

        private void RestoreSavedUiScale()
        {
            object savedUiScale;
            if (!ApplicationData.Current.LocalSettings.Values.TryGetValue("ui_scale", out savedUiScale))
                return;

            double parsedUiScale;
            if (Double.TryParse(Convert.ToString(savedUiScale, CultureInfo.InvariantCulture),
                NumberStyles.Any, CultureInfo.InvariantCulture, out parsedUiScale) &&
                !Double.IsNaN(parsedUiScale) && !Double.IsInfinity(parsedUiScale))
                _uiScale = Math.Max(0.50, Math.Min(2.00, parsedUiScale));
        }

        private async Task InitializePageAsync()
        {
            App.SetStartupStage("Чтение сохранённых настроек интерфейса");
            // The saved ui_scale and the initial dp/sp layout are already
            // restored synchronously in the constructor, before first presentation.
            await System.Threading.Tasks.Task.Yield();
            App.SetStartupStage("Подготовка аудиосистемы Марфы");
            await System.Threading.Tasks.Task.Yield();
            _marfaAudio = MarfaAudio;
            _marfaAudio.MediaEnded += (sender, args) => CompleteMarfaSpeechPlayback(true);
            _marfaAudio.MediaFailed += (sender, args) => CompleteMarfaSpeechPlayback(false);
            App.SetStartupStage("Подготовка голосового интерфейса");
            await System.Threading.Tasks.Task.Yield();
            _marfaOutput = new TextBlock();
            _marfaPendingSmartRule = RestorePendingMarfaSmartRule();
            App.SetStartupStage("Инициализация сценариев Марфы");
            await System.Threading.Tasks.Task.Yield();
            _marfaScenarioMonitor = new StoredScenarioMonitor(_marfaScenarioStore);
            _marfaCommandEngine = new MarfaCommandEngine(new StoredScenarioAdvisor(_marfaScenarioStore));
            App.SetStartupStage("Создание отрисовщика панели устройств");
            await System.Threading.Tasks.Task.Yield();
            _dashboardRenderer = new DashboardRenderer(DashboardTabsHost, DashboardHost, _dashboardSnapshot,
                page => { StatusText.Text = "Страница: " + page; },
                (device, widget, value) => DeviceCommandRequested?.Invoke(this,
                    new DeviceCommandRequestedEventArgs(device, widget, value)),
                (device, widget) => ShowTrainCommandDialog(device, widget),
                async (deviceId, widgetId, since) =>
                    (IList<HistoryPoint>)await _historyStore.LoadAsync(HistoryDeviceKey(deviceId), widgetId, since),
                () => ApplyTextScaleToTree(DashboardHost), dialog => ShowAndroidDialogAsync(dialog))
                { AvailableWidth = DashboardHost.ActualWidth, LayoutScale = AndroidDp.DensityScale, FontScale = _uiScale * AndroidDp.TextScaleCompatibility };
            if (_dashboardRenderer.ShowLastUpdated) _dashboardAgeRefreshTimer.Start();
            _dashboardRenderTimer.Tick += (sender, args) => {
                _dashboardRenderTimer.Stop();
                if (PageTitle.Text == "Главная" && _dashboardRenderer != null)
                    _dashboardRenderer.Render();
            };
            object showUpdated;
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue("show_last_updated", out showUpdated))
                _dashboardRenderer.ShowLastUpdated = Convert.ToBoolean(showUpdated);
            App.SetStartupStage("Запуск журнала диагностики");
            await System.Threading.Tasks.Task.Yield();
            _diagnostics.Add("App", "Приложение запущено.");
            MarfaCoreDiagnostics.Sink = message => _diagnostics.Add("Marfa", message);
            try
            {
                int reviewRows = _delayedCommandStore.GetAll().Count(item =>
                    String.Equals(item.ExecutionState, "NEEDS_REVIEW", StringComparison.OrdinalIgnoreCase));
                if (reviewRows > 0)
                    StatusText.Text = "В очереди " + reviewRows +
                        " частей команды требуют проверки после прерванной отправки. Автоматический повтор заблокирован.";
            }
            catch (Exception ex) { MarfaCoreDiagnostics.Log("MARFA delayed recovery notice failed: " + ex.Message); }
            App.SetStartupStage("Подключение обработчиков MQTT и UDP");
            await System.Threading.Tasks.Task.Yield();

            App.SetStartupStage("11a. Подписка на изменение состояния MQTT");
            await System.Threading.Tasks.Task.Yield();
            _mqtt.ConnectionChanged += connected =>
            {
                if (!connected)
                {
                    long offlineAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    foreach (var device in _mqtt.GetSnapshot())
                    {
                        if (device == null || String.IsNullOrWhiteSpace(device.Id)) continue;
                        _historyStore.RecordDeviceAvailability(HistoryDeviceKey(device.Id), false, offlineAt);
                        _historyDeviceOnlineStates[device.Id] = false;
                    }
                    _historySync.OnDisconnected();
                }
                var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    ConnectionIndicator.Foreground = new SolidColorBrush(connected
                        ? Color.FromArgb(255, 76, 175, 80) : Color.FromArgb(255, 240, 90, 90));
                    StatusText.Text = connected ? "MQTT подключён. Ожидание данных ESP32…" : "MQTT не подключён.";
                });
            };
            // Match Android: start app-to-app discovery only after SUBACK and
            // after the MQTT receive loop can consume peer responses.
            _mqtt.SubscriptionsReady += () =>
                _historySync.OnConnected(ReadMqttSetting(ActiveMqttProfileKey, ""), _mqtt.GetSnapshot());
            _historySync.Diagnostic += message => _diagnostics.Add("HistorySync", message);

            App.SetStartupStage("11b. Подписка на журнал MQTT");
            await System.Threading.Tasks.Task.Yield();
            _mqtt.Log += message =>
            {
                _diagnostics.Add("MQTT", message);
                var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => StatusText.Text = message);
            };

            App.SetStartupStage("11c. Подписка на список MQTT-устройств");
            await System.Threading.Tasks.Task.Yield();
            _mqtt.DevicesChanged += devices =>
            {
                var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () => SetDeviceSnapshot(devices));
            };
            _mqtt.WidgetChanged += (deviceId, online, widget) =>
            {
                var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal,
                    () => ApplyMqttWidgetUpdate(deviceId, online, widget));
            };

            App.SetStartupStage("11d. Подписка на список UDP-устройств");
            await System.Threading.Tasks.Task.Yield();
            _udpDiscovery.DevicesChanged += devices =>
            {
                var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    if (PageTitle.Text == "UDP") RenderUdpDeviceList(devices);
                });
            };

            App.SetStartupStage("11e. Подписка на диагностику UDP");
            await System.Threading.Tasks.Task.Yield();
            _udpDiscovery.Diagnostic += message =>
            {
                _diagnostics.Add("UDP", message);
                var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    _udpDiagnostic = message;
                    if (_udpDiagnosticLabel != null) _udpDiagnosticLabel.Text = message;
                    if (PageTitle.Text == "UDP") StatusText.Text = message;
                });
            };

            App.SetStartupStage("11f. Обработчики MQTT и UDP подключены");
            await System.Threading.Tasks.Task.Yield();
            App.SetStartupStage("Регистрация обработки команд устройств");
            await System.Threading.Tasks.Task.Yield();
            DeviceCommandRequested += async (sender, args) =>
            {
                // IoTManager's inputDate companion (<chart-id>-date) asks the
                // firmware to publish history for the selected day. To show a
                // continuous range, request every day through today and let the
                // MQTT model merge the returned files into one chart.
                string widgetId = args.Widget == null ? "" : args.Widget.Id ?? "";
                string definition = args.Widget == null ? "" : args.Widget.EffectiveDefinition ?? "";
                string chartId = widgetId.EndsWith("-date", StringComparison.OrdinalIgnoreCase)
                    ? widgetId.Substring(0, widgetId.Length - 5) : "";
                var chartWidget = String.IsNullOrEmpty(chartId) || args.Device == null
                    ? null : args.Device.Widgets.FirstOrDefault(x => String.Equals(x.Id, chartId, StringComparison.Ordinal));
                bool isChartDate = String.Equals(definition, "inputdate", StringComparison.OrdinalIgnoreCase) &&
                    MqttDeviceService.IsChartWidgetModel(chartWidget);

                if (isChartDate)
                {
                    DateTime firstDate;
                    if (!DateTime.TryParseExact((args.Value ?? "").Trim(), "dd.MM.yyyy",
                        CultureInfo.InvariantCulture, DateTimeStyles.None, out firstDate))
                    {
                        StatusText.Text = "Не удалось определить начальную дату графика.";
                        return;
                    }

                    DateTime lastDate = DateTime.Today;
                    if (firstDate > lastDate) lastDate = firstDate;
                    int dayCount = (lastDate.Date - firstDate.Date).Days;
                    if (dayCount > 3650)
                    {
                        StatusText.Text = "Слишком большой диапазон графика (более 10 лет).";
                        return;
                    }

                    for (int offset = 0; offset <= dayCount; offset++)
                    {
                        string dayValue = firstDate.Date.AddDays(offset).ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
                        string commandId = await _mqtt.SendControlWithIdAsync(args.Device.Id, widgetId,
                            dayValue, resetChartOnDate: offset == 0);
                        bool confirmed = !String.IsNullOrWhiteSpace(commandId) &&
                            await WaitForWidgetCommandConfirmationAsync(args.Device.Id, widgetId, commandId, 5500);
                        if (!confirmed)
                        {
                            StatusText.Text = String.IsNullOrWhiteSpace(commandId)
                                ? "Не удалось отправить запрос истории за " + dayValue + "."
                                : "ESP32 не подтвердила запрос истории за " + dayValue + ".";
                            return;
                        }
                    }

                    StatusText.Text = "Запрошена история графика с " +
                        firstDate.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) + " по " +
                        lastDate.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture) + ".";
                    return;
                }

                string ordinaryCommandId = await _mqtt.SendControlWithIdAsync(args.Device.Id, args.Widget.Id, args.Value);
                bool ordinaryConfirmed = !String.IsNullOrWhiteSpace(ordinaryCommandId) &&
                    await WaitForWidgetCommandConfirmationAsync(args.Device.Id, args.Widget.Id, ordinaryCommandId, 5500);
                if (!ordinaryConfirmed)
                {
                    var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal,
                        () => StatusText.Text = String.IsNullOrWhiteSpace(ordinaryCommandId)
                            ? "Команда не отправлена: MQTT недоступен или элемент не поддерживает управление."
                            : "ESP32 не подтвердила команду с панели управления.");
                }
            };
            App.SetStartupStage("Восстановление последнего снимка панели устройств");
            await System.Threading.Tasks.Task.Yield();
            SetDeviceSnapshot(_mqtt.GetSnapshot(), false, true);
            App.SetStartupStage("Построение главной панели устройств");
            await System.Threading.Tasks.Task.Yield();
            ShowDashboard();
            UpdateNavigation(HomeNav);
            App.SetStartupStage("Восстановление MQTT-подключения");
            await System.Threading.Tasks.Task.Yield();
            TryRestoreMqttConnection();
            _delayedCommandTimer.Tick += DelayedCommandTimer_Tick;
            _delayedCommandTimer.Start();
            _udpPruneTimer.Tick += (sender, args) => _udpDiscovery.PruneExpired();
            _udpPruneTimer.Start();
            App.SetStartupStage("Запуск UDP-обнаружения устройств");
            await System.Threading.Tasks.Task.Yield();
            try
            {
                await _udpDiscovery.StartAsync();
            }
            catch (Exception ex)
            {
                var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal,
                    () => StatusText.Text = "UDP: " + ex.Message);
            }
            App.SetStartupStage("Завершение создания главного экрана");
            await System.Threading.Tasks.Task.Yield();
        }

        public async Task OnAppSuspendingAsync()
        {
            if (_isSuspended) return;
            _isSuspended = true;
            _dashboardRenderTimer.Stop();
            CancelAllScenarioVerifications();
            System.Threading.Interlocked.Increment(ref _marfaCommandSequenceGeneration);
            System.Threading.Interlocked.Increment(ref _lifecycleGeneration);
            _marfaAwaitingVoiceConfirmation = false;
            _marfaVoiceConfirmation = false;
            _marfaActiveDialog?.Hide();
            _marfaWasListeningBeforeSuspend = _marfaRecognizer != null ||
                System.Threading.Interlocked.CompareExchange(ref _marfaStartRequests, 0, 0) > 0;
            System.Threading.Interlocked.Increment(ref _marfaSpeechGeneration);
            // A manual RecognizeAsync capture owns a separate SpeechRecognizer;
            // cancel it as well as the continuous session before suspension.
            try { _marfaOneShotOperation?.Cancel(); } catch { }
            // Cancel both active playback and a TTS operation that is still
            // synthesizing. SpeakMarfaAsync checks _isSuspended again after
            // synthesis, so a late stream cannot start playing after resume.
            try { if (_marfaAudio != null) _marfaAudio.Stop(); } catch { }
            CompleteMarfaSpeechPlayback(false);
            _marfaSpeaking = false;
            _delayedCommandTimer.Stop();
            // The OS may suspend while an MQTT publish/ack is in progress.
            // Persist a group-level review state before closing the socket so
            // resume cannot replay a partially dispatched composite command.
            foreach (var dispatchId in _delayedCommandsInFlight.ToList())
            {
                try
                {
                    var dispatching = _delayedCommandStore.GetAll().FirstOrDefault(item =>
                        String.Equals(item.Id, dispatchId, StringComparison.Ordinal));
                    if (dispatching != null) BlockDelayedCommandGroupInSession(dispatching);
                }
                catch (Exception ex)
                {
                    _delayedCommandsCompletedButNotRemoved.Add(dispatchId);
                    MarfaCoreDiagnostics.Log("MARFA suspend: could not quarantine in-flight delayed command " +
                        dispatchId + ": " + ex.Message);
                }
            }
            _udpPruneTimer.Stop();
            _udpDiscovery.Stop();
            // Invalidate queued command calls even if MQTT is already offline;
            // Stop() alone only advances the transport epoch on a state change.
            _mqtt.CancelPendingCommands();
            _mqtt.Stop();
            // The OS suspension deferral must remain open until the speech
            // session has actually stopped and its recognizer has been disposed.
            await StopMarfaContinuousAsync();
            _diagnostics.Add("Lifecycle", "Приложение приостановлено; распознаватель и сетевые службы остановлены.");
        }

        public async Task OnAppResumingAsync()
        {
            if (!_isSuspended) return;
            _isSuspended = false;
            _diagnostics.Add("Lifecycle", "Приложение возобновлено; восстановление сетевых служб.");
            int recoveredDelayedRows = _delayedCommandStore.RecoverInterruptedDispatches(_delayedCommandsInFlight);
            int reviewRows = 0;
            try
            {
                reviewRows = _delayedCommandStore.GetAll().Count(item =>
                    String.Equals(item.ExecutionState, "NEEDS_REVIEW", StringComparison.OrdinalIgnoreCase));
            }
            catch (Exception ex) { MarfaCoreDiagnostics.Log("MARFA delayed resume notice failed: " + ex.Message); }
            if (recoveredDelayedRows > 0 || reviewRows > 0)
                StatusText.Text = "После восстановления " + (recoveredDelayedRows > 0 ? "обнаружена незавершённая отправка; " : "") +
                    reviewRows + " частей команды требуют проверки. Автоматический повтор заблокирован.";
            _delayedCommandTimer.Start();
            _udpPruneTimer.Start();
            TryRestoreMqttConnection();
            if ((_marfaWasListeningBeforeSuspend || IsMarfaAutoStartEnabled() || _marfaPendingSmartRule != null) && _marfaOutput != null)
            {
                _marfaWasListeningBeforeSuspend = false;
                try
                {
                    await StartMarfaContinuousAsync(_marfaOutput);
                    if (_marfaPendingSmartRule != null)
                        await ResumePendingMarfaSmartRuleAsync(_marfaOutput);
                }
                catch (Exception ex)
                {
                    MarfaCoreDiagnostics.Log("MARFA resume failed: " + ex.Message);
                }
            }

            try
            {
                await _udpDiscovery.StartAsync();
            }
            catch (Exception ex)
            {
                _diagnostics.Add("UDP", "Не удалось восстановить UDP после возобновления: " + ex.Message);
                var ignored = Dispatcher.RunAsync(CoreDispatcherPriority.Normal,
                    () => StatusText.Text = "UDP: " + ex.Message);
            }
        }

        private void DashboardHost_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.NewSize.Width <= 0) return;
            if (PageTitle.Text == "История" && _historyChart != null)
                _historyChart.Width = Math.Max(1, e.NewSize.Width - AndroidDp.ToView(24));
            if (_dashboardRenderer == null) return;

            // Width and DPI scale are independent inputs. A display-scale change
            // or an orientation/height change can require a redraw even when the
            // DashboardHost width in UWP view pixels stays the same.
            bool widthChanged = Math.Abs(_dashboardRenderer.AvailableWidth - e.NewSize.Width) >= 1.0;
            double currentScale = AndroidDp.DensityScale;
            bool scaleChanged = Math.Abs(_dashboardRenderer.LayoutScale - currentScale) >= 0.001;
            _dashboardRenderer.AvailableWidth = e.NewSize.Width;
            _dashboardRenderer.LayoutScale = currentScale;
            if (!widthChanged && !scaleChanged) return;
            if (PageTitle.Text == "Главная")
            {
                _dashboardRenderer.Render();
            }
        }

        private void MainPage_SizeChanged(object sender, SizeChangedEventArgs e)
        {
            if (e.NewSize.Width <= 0 || e.NewSize.Height <= 0) return;

            // The dp-to-view factor was captured once at first screen initialization.
            // Current viewport dimensions may change for adaptive orientation/layout,
            // but they never change the dp unit or its conversion factor.
            bool isLandscape = AndroidLikeDimensions.GetIsLandscape(e.NewSize.Width, e.NewSize.Height);
            var dimensions = AndroidLikeDimensions.Calculate(
                e.NewSize.Height, _responsiveScale, isLandscape);
            _androidDimensions = dimensions;

            AppBarRow.Height = new GridLength(AndroidDp.ToView(dimensions.HeaderHeightDp));
            BottomNavigationRow.Height = new GridLength(AndroidDp.ToView(dimensions.NavigationBarHeightDp));
            SideMenu.Width = AndroidDp.ToView(200);

            // Android opens this navigation as a popup from the hamburger on every
            // viewport size; the bottom navigation remains visible at every width.
            MenuColumn.Width = new GridLength(0);
            SideMenu.Visibility = _menuOpen ? Visibility.Visible : Visibility.Collapsed;
            MenuDismissLayer.Visibility = _menuOpen ? Visibility.Visible : Visibility.Collapsed;
            BottomNavigation.Visibility = Visibility.Visible;

            // Apply the same dp-to-view-pixel conversion to every XAML and
            // dynamically-created page/control from immutable baseline dimensions.
            ApplyTextScaleToTree(this);
            ApplyBottomNavigationTextScale();
            ApplyMenuButtonMetrics();

            // These are updated after the baseline pass because the Android
            // orientation helper returns final view-pixel values for this viewport.
            SideMenu.Width = Math.Min(AndroidDp.ToView(200), e.NewSize.Width * 0.90);
            if (_historyChart != null)
            {
                _historyChart.Height = AndroidDp.ToView(dimensions.ChartHeightDp);
                _historyChart.Width = Math.Max(1, DashboardHost.ActualWidth - AndroidDp.ToView(24));
            }
            if (_historyChartScroll != null)
                _historyChartScroll.Height = AndroidDp.ToView(dimensions.ChartHeightDp + 10);
        }

        private void MenuGroup_Click(object sender, RoutedEventArgs e)
        {
            var clicked = sender as Button;
            if (clicked == null) return;

            string selected = clicked.Tag as string;
            if (String.IsNullOrWhiteSpace(selected)) return;

            string[] keys = { "Management", "Connections", "Data", "Settings", "Maintenance", "About" };
            string[] titles = { "УПРАВЛЕНИЕ", "ПОДКЛЮЧЕНИЯ", "ДАННЫЕ И ЖУРНАЛЫ", "НАСТРОЙКИ", "ОБСЛУЖИВАНИЕ", "О ПРИЛОЖЕНИИ" };
            for (int i = 0; i < keys.Length; i++)
            {
                var group = FindName("MenuGroup" + keys[i]) as StackPanel;
                var header = FindName("MenuHeader" + keys[i]) as Button;
                if (group == null || header == null) continue;

                bool isOpen = String.Equals(keys[i], selected, StringComparison.Ordinal) &&
                    group.Visibility != Visibility.Visible;
                group.Visibility = isOpen ? Visibility.Visible : Visibility.Collapsed;
                header.Content = titles[i];
            }
        }

        private void AttachMenuDismissHandlers()
        {
            string[] keys = { "Management", "Connections", "Data", "Settings", "Maintenance", "About" };
            foreach (string key in keys)
            {
                var group = FindName("MenuGroup" + key) as StackPanel;
                if (group == null) continue;
                foreach (var child in group.Children)
                {
                    var item = child as Button;
                    if (item != null) item.Click += MenuItemInvoked;
                }
            }
        }

        private void MenuItemInvoked(object sender, RoutedEventArgs e)
        {
            CloseSideMenu();
        }

        private void MenuDismissLayer_Tapped(object sender, TappedRoutedEventArgs e)
        {
            CloseSideMenu();
        }

        private void CloseSideMenu()
        {
            _menuOpen = false;
            SideMenu.Visibility = Visibility.Collapsed;
            MenuDismissLayer.Visibility = Visibility.Collapsed;
            ResetMenuGroups();
        }

        private void ResetMenuGroups()
        {
            string[] keys = { "Management", "Connections", "Data", "Settings", "Maintenance", "About" };
            string[] titles = { "УПРАВЛЕНИЕ", "ПОДКЛЮЧЕНИЯ", "ДАННЫЕ И ЖУРНАЛЫ", "НАСТРОЙКИ", "ОБСЛУЖИВАНИЕ", "О ПРИЛОЖЕНИИ" };
            for (int i = 0; i < keys.Length; i++)
            {
                var group = FindName("MenuGroup" + keys[i]) as StackPanel;
                var header = FindName("MenuHeader" + keys[i]) as Button;
                if (group != null) group.Visibility = Visibility.Collapsed;
                if (header != null) header.Content = titles[i];
            }
        }

        private void MenuButton_Click(object sender, RoutedEventArgs e)
        {
            if (_menuOpen)
            {
                CloseSideMenu();
                return;
            }

            // Android creates a fresh PopupMenu each time: start with all
            // submenu groups closed on every opening.
            ResetMenuGroups();
            _menuOpen = true;
            MenuColumn.Width = new GridLength(0);
            SideMenu.Visibility = Visibility.Visible;
            MenuDismissLayer.Visibility = Visibility.Visible;
        }

        private void SetSection(string title, string heading, string description)
        {
            _pendingCommandUiTimer.Stop();
            if (_dashboardRenderer != null)
                _dashboardRenderer.InvalidateRenderedState();
            PageTitle.Text = title;
            DashboardTabsHost.Visibility = Visibility.Collapsed;
            // Android keeps the current page name in the compact app bar and
            // starts the page content immediately below it (without a second title).
            SectionHeading.Text = heading;
            SectionHeading.Visibility = Visibility.Collapsed;
            SectionDescription.Text = description;
            SectionDescription.Visibility = Visibility.Collapsed;
            StatusText.Visibility = Visibility.Visible;
            StatusText.Text = "Раздел приложения";
            DashboardHost.Visibility = Visibility.Collapsed;
            CloseSideMenu();
            MenuColumn.Width = new GridLength(0);
        }

        private void UpdateNavigation(Button selected)
        {
            if (selected != null && !Object.ReferenceEquals(selected, MarfaNav))
                _selectedNavigation = selected;
            if (_selectedNavigation == null) _selectedNavigation = HomeNav;
            Button[] buttons = { HomeNav, MarfaNav, CommandsNav, HistoryNav, PendingNav };
            foreach (var button in buttons)
            {
                bool isSelected = Object.ReferenceEquals(button, _selectedNavigation);
                bool marfaActive = Object.ReferenceEquals(button, MarfaNav) && _marfaRecognizer != null;
                var content = button.Content as StackPanel;
                if (content == null) continue;
                button.Background = new SolidColorBrush(Color.FromArgb(255, 36, 37, 42));
                button.Foreground = new SolidColorBrush(Color.FromArgb(255, 202, 196, 208));
                var indicator = content.Children.OfType<Border>().FirstOrDefault();
                if (indicator != null)
                {
                    indicator.Background = new SolidColorBrush(marfaActive
                        ? Color.FromArgb(255, 23, 77, 53)
                        : isSelected ? Color.FromArgb(255, 74, 68, 88)
                        : Color.FromArgb(0, 0, 0, 0));
                    var glyph = indicator.Child as TextBlock;
                    if (glyph != null)
                        glyph.Foreground = new SolidColorBrush(marfaActive
                            ? Color.FromArgb(255, 105, 240, 174)
                            : isSelected ? Color.FromArgb(255, 232, 222, 248)
                            : Color.FromArgb(255, 202, 196, 208));
                }
                var label = content.Children.OfType<TextBlock>().FirstOrDefault();
                if (label != null)
                    label.Foreground = new SolidColorBrush(marfaActive
                        ? Color.FromArgb(255, 105, 240, 174)
                        : isSelected ? Color.FromArgb(255, 230, 225, 229)
                        : Color.FromArgb(255, 202, 196, 208));
            }
        }

        private void ShowDashboard()
        {
            PageTitle.Text = "Главная";
            DashboardTabsHost.Visibility = Visibility.Visible;
            SectionHeading.Text = "";
            SectionHeading.Visibility = Visibility.Collapsed;
            SectionDescription.Text = "Устройства ESP32 и элементы управления";
            SectionDescription.Visibility = Visibility.Collapsed;
            StatusText.Visibility = Visibility.Collapsed;
            StatusText.Text = _dashboardSnapshot.Devices.Count > 0
                ? "Восстановлены сохранённые данные: " + _dashboardSnapshot.Devices.Count +
                    " устройств. Статус OFFLINE до получения свежих данных MQTT."
                : "Нет сохранённых данных. Подключитесь к MQTT — приложение запросит конфигурацию устройств.";
            DashboardHost.Visibility = Visibility.Visible;
            _dashboardRenderer.Render();
            if (_dashboardRenderer.ShowLastUpdated) _dashboardAgeRefreshTimer.Start();
            _menuOpen = false;
            if (ActualWidth < 720)
            {
                MenuColumn.Width = new GridLength(0);
                SideMenu.Visibility = Visibility.Collapsed;
            }
        }

        // Receives the live device snapshot from the shared MQTT runtime.
        public void SetDeviceSnapshot(IEnumerable<DeviceModel> devices)
        {
            SetDeviceSnapshot(devices, true);
        }

        private void SetDeviceSnapshot(IEnumerable<DeviceModel> devices, bool evaluateLiveState)
        {
            SetDeviceSnapshot(devices, evaluateLiveState, false);
        }

        private void SetDeviceSnapshot(IEnumerable<DeviceModel> devices, bool evaluateLiveState, bool restoredSnapshot)
        {
            var incomingDevices = (devices ?? Enumerable.Empty<DeviceModel>()).Where(device => device != null).ToList();
            if (!evaluateLiveState && restoredSnapshot)
            {
                // The restored Online flag and widget values describe the last saved
                // snapshot only. The receiver was absent while this process was down,
                // so open an outage from the last known telemetry and baseline cached
                // timestamps. Do not feed those cached values back into the sampler.
                foreach (var device in incomingDevices)
                {
                    if (device == null || String.IsNullOrWhiteSpace(device.Id)) continue;
                    string deviceKey = HistoryDeviceKey(device.Id);
                    long lastTelemetry = (device.Widgets ?? new System.Collections.ObjectModel.ObservableCollection<WidgetModel>())
                        .Where(widget => widget != null)
                        .Select(widget => widget.LastUpdatedUnixMs)
                        .Where(timestamp => timestamp > 0).DefaultIfEmpty(0L).Max();
                    if (lastTelemetry > 0)
                        _historyStore.RecordDeviceAvailability(deviceKey, false, lastTelemetry);
                    _historyDeviceOnlineStates[device.Id] = false;
                    foreach (var widget in device.Widgets ?? new System.Collections.ObjectModel.ObservableCollection<WidgetModel>())
                    {
                        if (widget == null || String.IsNullOrWhiteSpace(widget.Id)) continue;
                        _historyWidgetLastProcessed[deviceKey + "/" + widget.Id] = widget.LastUpdatedUnixMs;
                    }
                }
            }
            if (evaluateLiveState)
            {
                long observedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                foreach (var device in incomingDevices)
                {
                    if (device == null || String.IsNullOrWhiteSpace(device.Id)) continue;
                    bool previousOnline;
                    if (_historyDeviceOnlineStates.TryGetValue(device.Id, out previousOnline) &&
                        previousOnline != device.Online)
                        _historyStore.RecordDeviceAvailability(HistoryDeviceKey(device.Id), device.Online, observedAt);
                    _historyDeviceOnlineStates[device.Id] = device.Online;
                }
            }
            bool dashboardWidgetChanged = HasDashboardWidgetChanged(incomingDevices);
            _dashboardSnapshot.Devices.Clear();
            foreach (var device in incomingDevices)
                {
                    _dashboardSnapshot.Devices.Add(device);
                    if (evaluateLiveState)
                    {
                        string deviceKey = HistoryDeviceKey(device.Id);
                        foreach (var widget in device.Widgets)
                        {
                            if (widget == null || !(widget.Type == "VALUE" || widget.Type == "INPUT" ||
                                widget.Type == "TOGGLE" || widget.Type == "BUTTON")) continue;
                            string historyKey = deviceKey + "/" + widget.Id;
                            long previousTimestamp;
                            if (!_historyWidgetLastProcessed.TryGetValue(historyKey, out previousTimestamp))
                                previousTimestamp = 0L;
                            if (widget.LastUpdatedUnixMs > previousTimestamp && widget.LastUpdatedUnixMs > 0)
                            {
                                _historyWidgetLastProcessed[historyKey] = widget.LastUpdatedUnixMs;
                                _historyStore.UpdateLatest(deviceKey, widget.Id, widget.Value, widget.LastUpdatedUnixMs);
                            }
                        }
                    }
                }
            if (evaluateLiveState)
            {
                CheckScenarioVerifications(_dashboardSnapshot.Devices);
                var triggered = _scenarioStore.Evaluate(_dashboardSnapshot.Devices, _mqtt.IsConnected);
                if (triggered.Count > 0) _ = ExecuteScenariosAsync(triggered);
                var deviations = _marfaScenarioMonitor.OnDevicesUpdated(BuildMarfaDeviceSnapshot());
                if (deviations.Count > 0) _ = ExecuteScenarioDeviationsAsync(deviations);
            }
            if (PageTitle.Text == "Главная")
            {
                if (dashboardWidgetChanged)
                {
                    // MQTT snapshots may contain many unchanged widgets. The renderer
                    // compares row signatures and rebuilds only widgets whose data changed.
                    // Debounce bursts so a burst of packets causes one DOM update pass.
                    _dashboardRenderTimer.Stop();
                    _dashboardRenderTimer.Start();
                }
            }
        }

        private void ApplyMqttWidgetUpdate(string deviceId, bool online, WidgetModel update)
        {
            if (String.IsNullOrWhiteSpace(deviceId) || update == null) return;
            var device = _dashboardSnapshot.Devices.FirstOrDefault(item =>
                String.Equals(item.Id, deviceId, StringComparison.Ordinal));
            var widget = device == null ? null : device.Widgets.FirstOrDefault(item =>
                String.Equals(item.Id, update.Id, StringComparison.Ordinal));
            if (device == null || widget == null)
            {
                SetDeviceSnapshot(_mqtt.GetSnapshot());
                return;
            }

            long observedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            bool previousOnline;
            if (_historyDeviceOnlineStates.TryGetValue(deviceId, out previousOnline) &&
                previousOnline != online)
                _historyStore.RecordDeviceAvailability(HistoryDeviceKey(deviceId), online, observedAt);
            _historyDeviceOnlineStates[deviceId] = online;
            device.Online = online;

            widget.Title = update.Title;
            widget.Type = update.Type;
            widget.DefinitionName = update.DefinitionName;
            widget.Value = update.Value;
            widget.Unit = update.Unit;
            widget.Page = update.Page;
            widget.Order = update.Order;
            widget.LastUpdatedUnixMs = update.LastUpdatedUnixMs;
            widget.ConfigJson = update.ConfigJson;
            widget.CommandState = update.CommandState;
            widget.CommandId = update.CommandId;
            widget.ExpectedCommandValue = update.ExpectedCommandValue;
            widget.StatusInfo = update.StatusInfo;
            widget.StatusColor = update.StatusColor;
            widget.StatusTopic = update.StatusTopic;

            if (widget.Type == "VALUE" || widget.Type == "INPUT" ||
                widget.Type == "TOGGLE" || widget.Type == "BUTTON")
            {
                string historyKey = HistoryDeviceKey(deviceId) + "/" + widget.Id;
                long previousTimestamp;
                if (!_historyWidgetLastProcessed.TryGetValue(historyKey, out previousTimestamp))
                    previousTimestamp = 0L;
                if (widget.LastUpdatedUnixMs > previousTimestamp && widget.LastUpdatedUnixMs > 0)
                {
                    _historyWidgetLastProcessed[historyKey] = widget.LastUpdatedUnixMs;
                    _historyStore.UpdateLatest(HistoryDeviceKey(deviceId), widget.Id,
                        widget.Value, widget.LastUpdatedUnixMs);
                }
            }

            CheckScenarioVerifications(_dashboardSnapshot.Devices);
            var triggered = _scenarioStore.Evaluate(_dashboardSnapshot.Devices, _mqtt.IsConnected);
            if (triggered.Count > 0) _ = ExecuteScenariosAsync(triggered);
            var deviations = _marfaScenarioMonitor.OnDevicesUpdated(BuildMarfaDeviceSnapshot());
            if (deviations.Count > 0) _ = ExecuteScenarioDeviationsAsync(deviations);

            if (PageTitle.Text == "Главная")
            {
                _dashboardRenderTimer.Stop();
                _dashboardRenderTimer.Start();
            }
        }

        private bool HasDashboardWidgetChanged(IEnumerable<DeviceModel> incomingDevices)
        {
            var incoming = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var device in incomingDevices)
            {
                if (device == null || String.IsNullOrWhiteSpace(device.Id)) continue;
                foreach (var widget in device.Widgets)
                {
                    if (widget == null || String.IsNullOrWhiteSpace(widget.Id)) continue;
                    string key = device.Id + "\u001f" + widget.Id;
                    incoming[key] = String.Join("\u001e", new[] {
                        widget.Title ?? "", widget.Type ?? "", widget.DefinitionName ?? "",
                        widget.Value ?? "", widget.Unit ?? "", widget.Page ?? "", widget.ConfigJson ?? "",
                        widget.CommandState ?? "", widget.CommandId ?? "", widget.ExpectedCommandValue ?? "",
                        widget.StatusInfo ?? "", widget.StatusColor ?? "", widget.StatusTopic ?? "",
                        widget.LastUpdatedUnixMs.ToString(CultureInfo.InvariantCulture),
                        device.Online ? "1" : "0"
                    });
                }
            }

            var previous = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var device in _dashboardSnapshot.Devices)
            {
                if (device == null || String.IsNullOrWhiteSpace(device.Id)) continue;
                foreach (var widget in device.Widgets)
                {
                    if (widget == null || String.IsNullOrWhiteSpace(widget.Id)) continue;
                    string key = device.Id + "\u001f" + widget.Id;
                    previous[key] = String.Join("\u001e", new[] {
                        widget.Title ?? "", widget.Type ?? "", widget.DefinitionName ?? "",
                        widget.Value ?? "", widget.Unit ?? "", widget.Page ?? "", widget.ConfigJson ?? "",
                        widget.CommandState ?? "", widget.CommandId ?? "", widget.ExpectedCommandValue ?? "",
                        widget.StatusInfo ?? "", widget.StatusColor ?? "", widget.StatusTopic ?? "",
                        widget.LastUpdatedUnixMs.ToString(CultureInfo.InvariantCulture),
                        device.Online ? "1" : "0"
                    });
                }
            }

            if (incoming.Count != previous.Count) return true;
            foreach (var item in incoming)
            {
                string oldValue;
                if (!previous.TryGetValue(item.Key, out oldValue) ||
                    !String.Equals(oldValue, item.Value, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private void StartScenarioVerification(AutomationScenario scenario)
        {
            if (scenario == null || !scenario.VerifyEnabled || String.IsNullOrWhiteSpace(scenario.VerifyWidgetId)) return;
            CancelScenarioVerification(scenario.Id);
            var cancellation = new System.Threading.CancellationTokenSource();
            var target = _dashboardSnapshot.Devices
                .SelectMany(device => device.Widgets ?? new System.Collections.ObjectModel.ObservableCollection<WidgetModel>())
                .Where(widget => widget != null && String.Equals(widget.Id, scenario.VerifyWidgetId, StringComparison.Ordinal))
                .ToList();
            long baselineTimestamp = target.Count == 1 ? target[0].LastUpdatedUnixMs : Int64.MaxValue;
            lock (_scenarioVerificationTasks)
            {
                _scenarioVerificationTasks[scenario.Id] = cancellation;
                _scenarioVerificationBaselines[scenario.Id] = baselineTimestamp;
            }
            int timeout = Math.Max(1, Math.Min(300, scenario.VerifyTimeoutSec <= 0 ? 30 : scenario.VerifyTimeoutSec));
            _diagnostics.Add("ScenarioVerify", "Ожидание подтверждения: " + scenario.Title + ", виджет " + scenario.VerifyWidgetId + ", " + timeout + " с.");
            Task.Delay(TimeSpan.FromSeconds(timeout), cancellation.Token).ContinueWith(async task =>
            {
                if (task.IsCanceled) return;
                await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    System.Threading.CancellationTokenSource current;
                    lock (_scenarioVerificationTasks)
                    {
                        if (!_scenarioVerificationTasks.TryGetValue(scenario.Id, out current) ||
                            !Object.ReferenceEquals(current, cancellation)) return;
                        _scenarioVerificationTasks.Remove(scenario.Id);
                        _scenarioVerificationBaselines.Remove(scenario.Id);
                    }
                    cancellation.Dispose();
                    var saved = _scenarioStore.GetAll().FirstOrDefault(x => x.Id == scenario.Id);
                    if (saved == null || !saved.Enabled || !saved.VerifyEnabled) return;
                    CompleteScenarioVerification(saved, false, "");
                });
            }, TaskScheduler.Default).Unwrap();
        }

        private void CancelAllScenarioVerifications()
        {
            string[] ids;
            lock (_scenarioVerificationTasks) ids = _scenarioVerificationTasks.Keys.ToArray();
            foreach (var id in ids) CancelScenarioVerification(id);
        }

        private void CancelScenarioVerification(string scenarioId)
        {
            if (String.IsNullOrWhiteSpace(scenarioId)) return;
            System.Threading.CancellationTokenSource pending;
            lock (_scenarioVerificationTasks)
            {
                if (!_scenarioVerificationTasks.TryGetValue(scenarioId, out pending)) return;
                _scenarioVerificationTasks.Remove(scenarioId);
                _scenarioVerificationBaselines.Remove(scenarioId);
            }
            pending.Cancel();
            pending.Dispose();
        }

        private void CheckScenarioVerifications(IEnumerable<DeviceModel> devices)
        {
            List<KeyValuePair<string, System.Threading.CancellationTokenSource>> pending;
            lock (_scenarioVerificationTasks) pending = _scenarioVerificationTasks.ToList();
            foreach (var entry in pending)
            {
                var scenario = _scenarioStore.GetAll().FirstOrDefault(x => x.Id == entry.Key);
                if (scenario == null || !scenario.Enabled || !scenario.VerifyEnabled)
                {
                    CancelScenarioVerification(entry.Key);
                    continue;
                }
                var matches = (devices ?? Enumerable.Empty<DeviceModel>())
                    .SelectMany(device => (device.Widgets ?? new System.Collections.ObjectModel.ObservableCollection<WidgetModel>())
                        .Where(widget => widget != null && String.Equals(widget.Id, scenario.VerifyWidgetId, StringComparison.Ordinal))
                        .Select(widget => new { Device = device, Widget = widget }))
                    .ToList();
                // Android verification is keyed by the global widgetId. Ambiguous
                // duplicate IDs are rejected rather than accepting an arbitrary value.
                if (matches.Count != 1) continue;
                long baselineTimestamp;
                lock (_scenarioVerificationTasks)
                {
                    if (!_scenarioVerificationBaselines.TryGetValue(entry.Key, out baselineTimestamp)) continue;
                }
                // DevicesChanged is also raised for local command-state snapshots.
                // Only a newer MQTT value event may satisfy verification; a stale
                // retained/current value must not confirm a command retroactively.
                if (matches[0].Widget.LastUpdatedUnixMs <= baselineTimestamp ||
                    matches[0].Widget.LastUpdatedUnixMs <= 0) continue;
                double actual;
                if (!Double.TryParse((matches[0].Widget.Value ?? "").Trim().Replace(',', '.'),
                    NumberStyles.Any, CultureInfo.InvariantCulture, out actual)) continue;
                bool success;
                switch (scenario.VerifyOperator ?? "=")
                {
                    case ">": success = actual > scenario.VerifyValue; break;
                    case ">=": success = actual >= scenario.VerifyValue; break;
                    case "<": success = actual < scenario.VerifyValue; break;
                    case "<=": success = actual <= scenario.VerifyValue; break;
                    default: success = Math.Abs(actual - scenario.VerifyValue) < 0.000001; break;
                }
                if (!success) continue;
                CancelScenarioVerification(entry.Key);
                CompleteScenarioVerification(scenario, true, matches[0].Widget.Value ?? "");
            }
        }

        private void CompleteScenarioVerification(AutomationScenario scenario, bool success, string rawValue)
        {
            string template = success ? scenario.VerifySuccessMessage : scenario.VerifyFailureMessage;
            string message = (template ?? (success ? "Подтверждение получено: {value}" : "Подтверждение не получено"))
                .Replace("{value}", rawValue ?? "")
                .Replace("{threshold}", scenario.VerifyValue.ToString("0.################", CultureInfo.InvariantCulture))
                .Replace("{device}", scenario.VerifyDeviceId ?? "")
                .Replace("{widget}", scenario.VerifyWidgetId ?? "");
            string title = (success ? "Подтверждение: " : "Не подтверждено: ") + scenario.Title;
            if (scenario.NotificationEnabled)
            {
                StatusText.Text = title + " — " + message;
                try
                {
                    var xml = ToastNotificationManager.GetTemplateContent(ToastTemplateType.ToastText02);
                    var nodes = xml.GetElementsByTagName("text");
                    nodes.Item(0).AppendChild(xml.CreateTextNode(title));
                    nodes.Item(1).AppendChild(xml.CreateTextNode(message));
                    ToastNotificationManager.CreateToastNotifier().Show(new ToastNotification(xml));
                }
                catch { }
            }
            else
            {
                _diagnostics.Add("ScenarioVerify", "Уведомление отключено для сценария " + scenario.Title);
            }
            _diagnostics.Add("ScenarioVerify", (success ? "Успех: " : "Тайм-аут: ") + scenario.Title + " — " + message);
        }

        private async Task ExecuteScenariosAsync(IList<AutomationScenario> scenarios, int? inheritedGeneration = null)
        {
            // Verification timeout starts at the trigger event, not when the
            // serialized MQTT action queue eventually reaches this scenario.
            foreach (var scenario in scenarios)
                if (scenario.VerifyEnabled) StartScenarioVerification(scenario);

            await _scenarioExecutionSemaphore.WaitAsync();
            try
            {
                int sequenceGeneration = inheritedGeneration ??
                    System.Threading.Interlocked.CompareExchange(ref _lifecycleGeneration, 0, 0);
                foreach (var scenario in scenarios)
                {
                    if (IsLifecycleSequenceCancelled(sequenceGeneration)) break;
                    if (scenario.NotificationEnabled)
                    {
                        var first = scenario.Conditions.FirstOrDefault();
                        var sensor = first == null ? null : _dashboardSnapshot.Devices
                            .SelectMany(x => x.Widgets).FirstOrDefault(x => x.Id == first.WidgetId);
                        string triggerValue = !String.IsNullOrEmpty(scenario.TriggerValue)
                            ? scenario.TriggerValue : (sensor == null ? "" : sensor.Value);
                        string message = (scenario.Message ?? "Условие выполнено")
                            .Replace("{value}", triggerValue)
                            .Replace("{threshold}", scenario.Threshold.ToString("0.################", CultureInfo.InvariantCulture))
                            .Replace("{device}", scenario.DeviceId ?? "")
                            .Replace("{widget}", scenario.WidgetId ?? "");
                        await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                        {
                            StatusText.Text = "Сценарий «" + scenario.Title + "»: " + message;
                            try
                            {
                                var toastXml = ToastNotificationManager.GetTemplateContent(ToastTemplateType.ToastText02);
                                var textNodes = toastXml.GetElementsByTagName("text");
                                textNodes.Item(0).AppendChild(toastXml.CreateTextNode(scenario.Title));
                                textNodes.Item(1).AppendChild(toastXml.CreateTextNode(message));
                                ToastNotificationManager.CreateToastNotifier().Show(new ToastNotification(toastXml));
                            }
                            catch { }
                        });
                    }

                    if (scenario.ActionType != "MQTT_CONTROL") continue;
                    var scenarioActions = scenario.Actions;
                    if ((scenarioActions == null || scenarioActions.Count == 0) &&
                        !String.IsNullOrWhiteSpace(scenario.ActionDeviceId) &&
                        !String.IsNullOrWhiteSpace(scenario.ActionWidgetId))
                    {
                        scenarioActions = new List<AutomationAction> {
                            new AutomationAction {
                                DeviceId = scenario.ActionDeviceId,
                                WidgetId = scenario.ActionWidgetId,
                                Value = String.IsNullOrWhiteSpace(scenario.ActionValue) ? "1" : scenario.ActionValue
                            }
                        };
                    }

                    foreach (var action in scenarioActions ?? new List<AutomationAction>())
                    {
                        if (IsLifecycleSequenceCancelled(sequenceGeneration)) break;
                        string actionValue = String.IsNullOrWhiteSpace(action.Value) ? "1" : action.Value;
                        string commandId;
                        try
                        {
                            commandId = await _mqtt.SendControlWithIdAsync(action.DeviceId, action.WidgetId, actionValue);
                        }
                        catch (Exception ex)
                        {
                            _diagnostics.Add("ScenarioAction", "Ошибка публикации " +
                                scenario.Title + " → " + action.DeviceId + "/" + action.WidgetId + ": " + ex.Message);
                            continue;
                        }
                        if (String.IsNullOrWhiteSpace(commandId))
                        {
                            // Android treats the sender result as PUBLISH acceptance only;
                            // /status acknowledgement is tracked independently.
                            _diagnostics.Add("ScenarioAction", "Публикация не принята: " +
                                scenario.Title + " → " + action.DeviceId + "/" + action.WidgetId);
                            continue;
                        }
                        if (_isSuspended || IsWidgetCommandCancelled(action.DeviceId, action.WidgetId, commandId))
                            break;
                    }
                }
            }
            finally
            {
                _scenarioExecutionSemaphore.Release();
            }
        }

        private async Task ExecuteScenarioDeviationsAsync(IList<StoredScenarioDeviation> deviations)
        {
            foreach (var deviation in deviations)
            {
                await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, () =>
                {
                    StatusText.Text = deviation.Message;
                    try
                    {
                        var toastXml = ToastNotificationManager.GetTemplateContent(ToastTemplateType.ToastText02);
                        var textNodes = toastXml.GetElementsByTagName("text");
                        textNodes.Item(0).AppendChild(toastXml.CreateTextNode("Марфа: отклонение от сценария"));
                        textNodes.Item(1).AppendChild(toastXml.CreateTextNode(deviation.Message));
                        ToastNotificationManager.CreateToastNotifier().Show(new ToastNotification(toastXml));
                    }
                    catch (Exception ex) { MarfaCoreDiagnostics.Log("MARFA scenario toast failed: " + ex.Message); }
                });
            }
        }

        private async void Update_Click(object sender, RoutedEventArgs e)
        {
            SetSection("Обновление", "Обновление приложения", "Проверка канала Windows 10 Mobile…");
            // Android update UI contract: 24sp heading, 14sp description/status,
            // compact progress indicator and one prominent download action.
            SectionHeading.Visibility = Visibility.Visible;
            SectionHeading.FontSize = AndroidDp.ToSp(24, _uiScale * AndroidDp.TextScaleCompatibility);
            SectionHeading.Tag = "AndroidSp:24";
            SectionHeading.Margin = new Thickness(0, 0, 0, 4);
            SectionDescription.Visibility = Visibility.Visible;
            SectionDescription.FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility);
            SectionDescription.Tag = "AndroidSp:14";
            SectionDescription.Text = "Проверка канала Windows 10 Mobile…";
            SectionDescription.Margin = new Thickness(0, 0, 0, 8);
            StatusText.Visibility = Visibility.Visible;
            StatusText.FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility);
            StatusText.Tag = "AndroidSp:14";
            StatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 144, 202, 249));
            StatusText.Text = "Проверяю последнюю версию…";
            StatusText.Margin = new Thickness(0, 0, 0, 4);
            UpdateProgressBar.Height = 8;
            UpdateProgressBar.Margin = new Thickness(0, 8, 0, 4);
            UpdateProgressText.FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility);
            UpdateProgressText.Tag = "AndroidSp:12";
            UpdateProgressText.Foreground = new SolidColorBrush(Color.FromArgb(255, 185, 185, 193));
            UpdateProgressText.Margin = new Thickness(0, 2, 0, 0);
            UpdateDownloadButton.Style = (Style)Application.Current.Resources["AndroidFilledButtonStyle"];
            UpdateDownloadButton.Content = "Скачать и установить";
            UpdateDownloadButton.FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility);
            UpdateDownloadButton.Tag = "AndroidSp:14";
            UpdateDownloadButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            UpdateDownloadButton.Margin = new Thickness(0, 8, 0, 0);
            UpdateDownloadButton.Visibility = Visibility.Collapsed;
            UpdateProgressBar.Visibility = Visibility.Collapsed;
            UpdateProgressText.Visibility = Visibility.Collapsed;
            UpdateProgressBar.Value = 0;
            _pendingUpdateManifest = null;
            DashboardHost.Visibility = Visibility.Collapsed;
            ApplyTextScaleToTree(ContentStack);
            try
            {
                var result = await UpdateService.CheckAsync();
                if (!result.Manifest.Enabled)
                {
                    StatusText.Text = "Канал обновлений пока не опубликован. Текущая версия: " + result.CurrentVersion;
                    return;
                }
                if (!result.IsUpdateAvailable)
                {
                    StatusText.Text = "Установлена актуальная версия: " + result.CurrentVersion;
                    return;
                }
                _pendingUpdateManifest = result.Manifest;
                SectionDescription.Text = "Доступна версия " + result.AvailableVersion + ". " +
                    (result.Manifest.ReleaseNotes ?? "");
                StatusText.Text = "Текущая версия: " + result.CurrentVersion +
                    ". Перед загрузкой будет проверена SHA-256.";
                UpdateDownloadButton.Visibility = Visibility.Visible;
                ApplyTextScaleToTree(ContentStack);
            }
            catch (Exception ex)
            {
                StatusText.Text = "Не удалось проверить обновление: " + ex.Message;
            }
        }

        private async void DownloadUpdate_Click(object sender, RoutedEventArgs e)
        {
            UpdateDownloadButton.IsEnabled = false;
            StatusText.Text = "Загрузка обновления и проверка контрольной суммы…";
            try
            {
                UpdateProgressBar.Visibility = Visibility.Visible;
                UpdateProgressText.Visibility = Visibility.Visible;
                UpdateProgressBar.IsIndeterminate = true;
                UpdateProgressBar.Value = 0;
                UpdateProgressText.Text = "Подготовка загрузки…";
                var downloadClock = Stopwatch.StartNew();
                StorageFile file = await UpdateService.DownloadAndVerifyAsync(
                    _pendingUpdateManifest,
                    (received, total) =>
                    {
                        double seconds = Math.Max(downloadClock.Elapsed.TotalSeconds, 0.1);
                        double bytesPerSecond = received / seconds;
                        string speed = bytesPerSecond >= 1024 * 1024
                            ? (bytesPerSecond / 1024 / 1024).ToString("0.00") + " МБ/с"
                            : (bytesPerSecond / 1024).ToString("0") + " КБ/с";
                        if (total > 0)
                        {
                            UpdateProgressBar.IsIndeterminate = false;
                            UpdateProgressBar.Value = Math.Min(100.0, received * 100.0 / total);
                            UpdateProgressText.Text = (received / 1024.0 / 1024.0).ToString("0.00") +
                                " из " + (total / 1024.0 / 1024.0).ToString("0.00") +
                                " МБ  •  " + UpdateProgressBar.Value.ToString("0") + "%  •  " + speed;
                        }
                        else
                        {
                            UpdateProgressBar.IsIndeterminate = true;
                            UpdateProgressText.Text = (received / 1024.0 / 1024.0).ToString("0.00") +
                                " МБ  •  " + speed;
                        }
                    });
                downloadClock.Stop();
                UpdateProgressBar.IsIndeterminate = false;
                UpdateProgressBar.Value = 100;
                UpdateProgressText.Text = "Загрузка завершена. Проверка SHA-256…";

                UpdateProgressText.Text = "SHA-256 совпадает. Подготовка установки через Device Portal…";
                var portal = await RequestDevicePortalCredentialsAsync();
                if (portal == null)
                {
                    StatusText.Text = "Установка отменена. Загруженный пакет сохранён для следующей попытки.";
                    return;
                }

                StatusText.Text = "Отправка пакета установщику Lumia…";
                UpdateProgressBar.IsIndeterminate = true;
                UpdateProgressText.Text = "Передача пакета Device Portal по локальной сети. Не закрывайте приложение…";
                string installMessage = await UpdateService.InstallViaDevicePortalAsync(
                    file, portal.Address);

                UpdateProgressBar.IsIndeterminate = false;
                UpdateProgressBar.Value = 100;
                UpdateProgressText.Text = "Запрос установки принят устройством.";
                StatusText.Text = installMessage;
            }
            catch (Exception ex)
            {
                var details = ex.GetType().FullName +
                    " (HRESULT 0x" + ex.HResult.ToString("X8") + "): " + ex.Message;
                if (ex.InnerException != null)
                    details += "\nВнутренняя ошибка: " + ex.InnerException.GetType().FullName +
                        " (HRESULT 0x" + ex.InnerException.HResult.ToString("X8") + "): " +
                        ex.InnerException.Message;
                StatusText.Text = "Не удалось установить обновление.";
                StatusText.Foreground = new SolidColorBrush(Color.FromArgb(255, 239, 154, 154));
                UpdateProgressText.Text = details;
                UpdateProgressText.Visibility = Visibility.Visible;
            }
            finally
            {
                UpdateDownloadButton.IsEnabled = true;
                ApplyTextScaleToTree(ContentStack);
            }
        }

        private TaskCompletionSource<DevicePortalCredentials> _portalCredentialsCompletion;

        private Task<DevicePortalCredentials> RequestDevicePortalCredentialsAsync()
        {
            PortalAddressBox.Text = UpdateService.GetDevicePortalAddress();
            _portalCredentialsCompletion = new TaskCompletionSource<DevicePortalCredentials>();
            DevicePortalOverlay.Visibility = Visibility.Visible;
            return _portalCredentialsCompletion.Task;
        }

        private void PortalCancel_Click(object sender, RoutedEventArgs e)
        {
            DevicePortalOverlay.Visibility = Visibility.Collapsed;
            if (_portalCredentialsCompletion != null)
                _portalCredentialsCompletion.TrySetResult(null);
        }

        private void PortalContinue_Click(object sender, RoutedEventArgs e)
        {
            if (string.IsNullOrWhiteSpace(PortalAddressBox.Text))
            {
                StatusText.Text = "Укажите IP-адрес Lumia в локальной сети.";
                return;
            }

            try
            {
                UpdateService.SaveDevicePortalAddress(PortalAddressBox.Text);
                var result = new DevicePortalCredentials
                {
                    Address = PortalAddressBox.Text.Trim(),
                };
                DevicePortalOverlay.Visibility = Visibility.Collapsed;
                if (_portalCredentialsCompletion != null)
                    _portalCredentialsCompletion.TrySetResult(result);
            }
            catch (Exception ex)
            {
                StatusText.Text = "Не удалось сохранить адрес Device Portal: " + ex.Message;
            }
        }

        private void Home_Click(object sender, RoutedEventArgs e)
        {
            ShowDashboard();
            UpdateNavigation(HomeNav);
        }

        private async void Marfa_Click(object sender, RoutedEventArgs e)
        {
            // Android's center navigation item toggles continuous Marfa listening
            // without leaving the current dashboard/history screen.
            if (_marfaRecognizer != null)
            {
                await StopMarfaContinuousAsync();
                if (_marfaOutput != null) _marfaOutput.Text = "Прослушивание выключено.";
            }
            else
            {
                if (_marfaOutput == null) _marfaOutput = new TextBlock();
                try { await StartMarfaContinuousAsync(_marfaOutput); }
                catch (Exception ex) { _marfaOutput.Text = "Не удалось запустить Марфу: " + ex.Message; }
            }
            UpdateNavigation(_selectedNavigation ?? HomeNav);
        }


        // Explicit Android 5.1.1 button variants. Keep the content as text so
        // existing click handlers and dynamic captions continue to work.
        private Button AndroidFilledButton(string content)
        {
            return new Button {
                Content = content,
                Style = (Style)Application.Current.Resources["AndroidFilledButtonStyle"]
            };
        }

        private Button AndroidOutlinedButton(string content)
        {
            return new Button {
                Content = content,
                Style = (Style)Application.Current.Resources["AndroidOutlinedButtonStyle"]
            };
        }

        private Button AndroidTextButton(string content)
        {
            return new Button {
                Content = content,
                Style = (Style)Application.Current.Resources["AndroidTextButtonStyle"]
            };
        }


        // Android 5.1.1 scenarioHub tabs are TextView chips inside a shared
        // rounded container, not ordinary Android/Windows buttons.
        private Border CreateScenarioHubTabs(Action<int> onSelect)
        {
            var tabs = new Grid();
            tabs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            tabs.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            for (int mode = 0; mode < 2; mode++)
            {
                int selectedMode = mode;
                bool selected = _scenarioHubMode == mode;
                var label = new TextBlock {
                    Text = mode == 0 ? "Логика устройств" : "Мои правила",
                    FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                    Foreground = new SolidColorBrush(selected
                        ? Color.FromArgb(255, 36, 27, 50)
                        : Color.FromArgb(255, 188, 182, 200)),
                    FontWeight = selected ? Windows.UI.Text.FontWeights.Bold : Windows.UI.Text.FontWeights.Normal,
                    TextAlignment = TextAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    VerticalAlignment = VerticalAlignment.Center,
                    Padding = new Thickness(6, 12, 6, 12)
                };
                var chip = new Border {
                    Background = selected
                        ? new SolidColorBrush(Color.FromArgb(255, 208, 188, 255))
                        : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                    CornerRadius = new CornerRadius(12),
                    Child = label,
                    IsTapEnabled = true
                };
                chip.Tapped += (sender, args) => {
                    if (_scenarioHubMode != selectedMode && onSelect != null)
                        onSelect(selectedMode);
                };
                if (mode == 0) chip.Margin = new Thickness(0, 0, 4, 0);
                Grid.SetColumn(chip, mode);
                tabs.Children.Add(chip);
            }

            return new Border {
                Background = new SolidColorBrush(Color.FromArgb(255, 37, 35, 42)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 69, 65, 77)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(4),
                Child = tabs
            };
        }

        private void ShowMarfa()
        {
            SetSection("Марфа", "Марфа", "Управление устройствами с помощью текстовых и голосовых команд.");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();

            // Android pageContent already supplies the 10dp outer top inset.
            // Do not add a second 8dp offset inside the page.
            var root = new StackPanel { Margin = new Thickness(0) };
            Func<string, string, StackPanel> addCard = (title, description) =>
            {
                var card = new StackPanel { Margin = new Thickness(0, 0, 0, 12) };
                var frame = new Border {
                    Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43)),
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(14),
                    Padding = new Thickness(14, 12,
                        14, 12),
                    Child = card
                };
                card.Children.Add(new TextBlock {
                    Text = title, FontSize = AndroidDp.ToSp(17, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:17",
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    Margin = new Thickness(0, 0, 0, 3)
                });
                if (!String.IsNullOrWhiteSpace(description))
                    card.Children.Add(new TextBlock {
                        Text = description, FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", TextWrapping = TextWrapping.Wrap,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)),
                        Margin = new Thickness(0, 0, 0, 8)
                    });
                root.Children.Add(frame);
                return card;
            };

            var header = new StackPanel { Margin = new Thickness(0, 2, 0, 8) };
            header.Children.Add(new TextBlock {
                Text = "Марфа",
                FontSize = AndroidDp.ToSp(24, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:24",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244))
            });
            header.Children.Add(new TextBlock {
                Text = "Управление устройствами с помощью текстовых и голосовых команд.",
                FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178))
            });
            root.Children.Add(header);

            var commandCard = addCard("Новая команда",
                "Введите задачу или продиктуйте её. Перед выполнением Марфа запросит подтверждение, если оно необходимо.");
            var commandInput = new TextBox {
                PlaceholderText = "Например: открой форточку через 20 минут",
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                MinHeight = 86, MaxHeight = 140,
                FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility),
                Tag = "AndroidSp:16",
                Padding = new Thickness(12, 10, 12, 10),
                Margin = new Thickness(0, 6, 0, 8)
            };
            // Preserve the Android EditText's 12x10dp inner spacing through the
            // common control-style pass while retaining the shared text scaling.
            commandCard.Children.Add(commandInput);

            var voiceInput = AndroidOutlinedButton("🎤 Голосовой ввод");
            voiceInput.HorizontalAlignment = HorizontalAlignment.Stretch;
            voiceInput.Margin = new Thickness(0, 0, 0, 7);
            voiceInput.Click += async (sender, args) =>
            {
                voiceInput.IsEnabled = false;
                try
                {
                    if (_marfaOutput == null) _marfaOutput = new TextBlock();
                    _marfaOutput.Text = "Слушаю разовую голосовую команду…";
                    string spoken = await RecognizeMarfaOnceAsync();
                    if (String.IsNullOrWhiteSpace(spoken))
                        _marfaOutput.Text = "Команда не распознана.";
                    else
                    {
                        commandInput.Text = spoken;
                        _marfaOutput.Text = "Распознано: «" + spoken + "»";
                    }
                }
                catch (Exception ex)
                {
                    if (_marfaOutput == null) _marfaOutput = new TextBlock();
                    _marfaOutput.Text = "Ошибка голосового ввода: " + ex.Message;
                }
                finally { voiceInput.IsEnabled = true; }
            };
            commandCard.Children.Add(voiceInput);

            var previewPlan = AndroidOutlinedButton("Проверить план (без выполнения)");
            previewPlan.HorizontalAlignment = HorizontalAlignment.Stretch;
            previewPlan.Margin = new Thickness(0, 0, 0, 7);
            previewPlan.Click += async (sender, args) =>
            {
                string phrase = (commandInput.Text ?? "").Trim();
                if (phrase.Length == 0)
                {
                    var emptyDialog = new ContentDialog {
                        Title = "Проверка плана Марфы",
                        Content = "Сначала введите команду для проверки.",
                        SecondaryButtonText = "Закрыть"
                    };
                    await ShowAndroidDialogAsync(emptyDialog);
                    return;
                }

                try
                {
                    var snapshot = BuildMarfaDeviceSnapshot();
                    var engine = new MarfaCommandEngine(new StoredScenarioAdvisor(_marfaScenarioStore));
                    var parsed = engine.Parse(phrase, snapshot);
                    var report = new StringBuilder();
                    report.AppendLine("Марфа: " + parsed.Reply);

                    if (parsed.Action != LocalCommandAction.CONTROL ||
                        parsed.ActionItems == null || parsed.ActionItems.Count == 0)
                    {
                        report.AppendLine();
                        report.AppendLine("План управления не построен.");
                    }
                    else
                    {
                        var plan = IoTScenarioCommandPlanner.Plan(
                            parsed.ActionItems, snapshot, _marfaScenarioStore.GetAll());
                        if (!String.IsNullOrWhiteSpace(plan.BlockedReason))
                        {
                            report.AppendLine();
                            report.AppendLine("НЕ БУДЕТ ВЫПОЛНЕНО:");
                            report.AppendLine(plan.BlockedReason);
                        }
                        else
                        {
                            if (plan.Prerequisites.Count > 0)
                            {
                                report.AppendLine();
                                report.AppendLine("СНАЧАЛА — ЗАВИСИМОСТИ:");
                                foreach (var item in plan.Prerequisites)
                                    report.AppendLine("• " + item.WidgetId + " = " + item.Value);
                            }

                            report.AppendLine();
                            report.AppendLine("ПОРЯДОК ДЕЙСТВИЙ:");
                            foreach (var item in plan.Actions)
                            {
                                var device = snapshot.FirstOrDefault(x => x.Id == item.DeviceId);
                                var widget = device == null ? null : device.Widgets.FirstOrDefault(x => x.Id == item.WidgetId);
                                string title = widget == null ? item.WidgetId : widget.Title;
                                report.AppendLine("• " + title + " = " + item.Value +
                                    " [ID: " + item.WidgetId + "]");
                            }
                            if (plan.Actions.Count == 0)
                                report.AppendLine("Действий не найдено.");
                        }
                    }

                    report.AppendLine();
                    report.AppendLine("Это только предпросмотр. MQTT-команды не отправлялись.");
                    var dialog = new ContentDialog {
                        Title = "План Марфы — без выполнения",
                        Content = new ScrollViewer {
                            Content = new TextBlock {
                                Text = report.ToString(),
                                TextWrapping = TextWrapping.Wrap,
                                IsTextSelectionEnabled = true
                            },
                            MaxHeight = 420,
                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto
                        },
                        SecondaryButtonText = "Закрыть"
                    };
                    await ShowAndroidDialogAsync(dialog);
                }
                catch (Exception ex)
                {
                    var errorDialog = new ContentDialog {
                        Title = "Проверка плана Марфы",
                        Content = "Не удалось построить план: " + ex.Message,
                        SecondaryButtonText = "Закрыть"
                    };
                    await ShowAndroidDialogAsync(errorDialog);
                }
            };
            commandCard.Children.Add(previewPlan);

            var send = AndroidFilledButton("Отправить команду");
            send.HorizontalAlignment = HorizontalAlignment.Stretch;
            send.Click += async (sender, args) =>
            {
                string phrase = (commandInput.Text ?? "").Trim();
                if (phrase.Length == 0)
                {
                    var emptyDialog = new ContentDialog {
                        Title = "Введите команду",
                        Content = "Напишите, что нужно сделать, или воспользуйтесь голосовым вводом.",
                        SecondaryButtonText = "Понятно"
                    };
                    await ShowAndroidDialogAsync(emptyDialog);
                    return;
                }
                send.IsEnabled = false;
                try
                {
                    if (_marfaOutput == null) _marfaOutput = new TextBlock();
                    _marfaOutput.Text = "Марфа обрабатывает команду…";
                    await HandleMarfaRecognizedTextAsync("Марфа " + phrase, _marfaOutput);
                }
                catch (Exception ex)
                {
                    if (_marfaOutput == null) _marfaOutput = new TextBlock();
                    _marfaOutput.Text = "Не удалось обработать команду: " + ex.Message;
                }
                finally { send.IsEnabled = true; }
            };
            commandCard.Children.Add(send);

            var statusCard = addCard("Состояние Марфы", null);
            if (_marfaOutput == null) _marfaOutput = new TextBlock();
            _marfaOutput.TextWrapping = TextWrapping.Wrap;
            _marfaOutput.FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility);
                _marfaOutput.Tag = "AndroidSp:14";
            _marfaOutput.Foreground = new SolidColorBrush(Color.FromArgb(255, 144, 202, 249));
            if (String.IsNullOrWhiteSpace(_marfaOutput.Text))
                _marfaOutput.Text = "Ожидаю команду.";
            statusCard.Children.Add(_marfaOutput);
            statusCard.Children.Add(new TextBlock {
                Text = _marfaRecognizer != null ? "● Постоянное прослушивание включено" : "○ Постоянное прослушивание выключено",
                FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(_marfaRecognizer != null
                    ? Color.FromArgb(255, 105, 240, 174)
                    : Color.FromArgb(255, 170, 170, 178)),
                Margin = new Thickness(0, 8, 0, 2)
            });
            statusCard.Children.Add(new TextBlock {
                Text = "Постоянное прослушивание включается центральной кнопкой «Марфа» в нижней панели.",
                FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12", TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178))
            });

            var autoCard = addCard("Автоматический запуск", "Можно запускать Марфу автоматически при открытии приложения.");
            var autoStart = new CheckBox {
                Content = "Запускать Марфу при открытии приложения",
                IsChecked = IsMarfaAutoStartEnabled(),
                Margin = new Thickness(0, 4, 0, 2)
            };
            autoStart.Checked += async (sender, args) =>
            {
                ApplicationData.Current.LocalSettings.Values["marfa_auto_start"] = true;
                if (_marfaRecognizer == null)
                {
                    try { await StartMarfaContinuousAsync(_marfaOutput); }
                    catch (Exception ex) { _marfaOutput.Text = "Не удалось запустить Марфу: " + ex.Message; }
                    ShowMarfa();
                }
            };
            autoStart.Unchecked += (sender, args) =>
            {
                ApplicationData.Current.LocalSettings.Values["marfa_auto_start"] = false;
            };
            autoCard.Children.Add(autoStart);

            var quickCard = addCard("Быстрый доступ", "Дополнительные инструменты Марфы.");
            var scenarios = AndroidOutlinedButton("Сценарии устройств");
            scenarios.HorizontalAlignment = HorizontalAlignment.Stretch;
            scenarios.Click += (sender, args) => ShowMarfaDeviceScenarios();
            quickCard.Children.Add(scenarios);
            var pending = AndroidOutlinedButton("Отложенные команды");
            pending.Margin = new Thickness(0, 7, 0, 0);
            pending.HorizontalAlignment = HorizontalAlignment.Stretch;
            pending.Click += (sender, args) => { SetSection("Отложенные", "Отложенные команды", "Запланированные действия устройств."); ShowPendingCommands(); };
            quickCard.Children.Add(pending);

            var trained = _trainedCommandStore.Load();
            var trainedCard = addCard("Обученные команды", trained.Count == 0
                ? "Сначала создайте команды в разделе «Обученные фразы»."
                : "Фразы, которые Марфа распознаёт как сохранённые команды.");
            foreach (var command in trained)
            {
                var device = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == command.DeviceId);
                var widget = device == null ? null : device.Widgets.FirstOrDefault(x => x.Id == command.WidgetId);
                trainedCard.Children.Add(new TextBlock {
                    Text = "• " + command.Phrase + " — " + (device == null ? command.DeviceId : device.Name) +
                        " / " + (widget == null ? command.WidgetId : widget.Title),
                    TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                    Margin = new Thickness(0, 4, 0, 4)
                });
            }

            DashboardHost.Children.Add(root);
            ApplyTextScaleToTree(root);
        }

        private void ShowDeviceScenarios()
        {
            SetSection("Марфа", "Сценарии устройств", "Сценарии DSL используются ядром Марфы для определения зависимостей между логическими элементами ESP32.");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();

            var root = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            root.Children.Add(new TextBlock { Text = "Доступные элементы ESP32", FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18", FontWeight = Windows.UI.Text.FontWeights.SemiBold });
            var available = BuildMarfaDeviceSnapshot().SelectMany(d => d.Widgets.Select(w =>
                d.Name + ": " + w.Id + " — " + (String.IsNullOrWhiteSpace(w.Title) ? w.Id : w.Title) +
                " [" + w.Type + ", " + (w.Value ?? "—") + (String.IsNullOrWhiteSpace(w.Unit) ? "" : " " + w.Unit) + "]")).ToList();
            root.Children.Add(new TextBlock {
                Text = available.Count == 0 ? "Устройства пока не подключены." : String.Join("\n", available),
                TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 153, 153, 153)),
                Margin = new Thickness(0, 4, 0, 12)
            });
            root.Children.Add(new TextBlock { Text = "Новый сценарий", FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18", FontWeight = Windows.UI.Text.FontWeights.SemiBold });
            var title = new TextBox {
                Header = "Название", PlaceholderText = "Например, Управление дверью",
                AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap,
                MinHeight = 56
            };
            var source = new TextBox {
                Header = "Текст сценария",
                PlaceholderText = "if vbtn78 == 1 then { btn43 = 1; }",
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap,
                MinHeight = 120, VerticalAlignment = VerticalAlignment.Stretch
            };
            root.Children.Add(title);
            root.Children.Add(source);
            root.Children.Add(new TextBlock {
                Text = "Поддерживаются IF / THEN / ELSE, блоки { }, присваивания = и :=, сравнения, арифметика, логические & и |, а также функции getHours(), getMinutes(), getHHMM() и другие функции времени.",
                TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", Margin = new Thickness(0, 6, 0, 8)
            });
            string editingScenarioId = null;
            bool editingScenarioEnabled = true;
            var save = AndroidFilledButton("Проверить и сохранить сценарий");
            save.Click += (sender, args) =>
            {
                if (String.IsNullOrWhiteSpace(title.Text) || String.IsNullOrWhiteSpace(source.Text))
                {
                    StatusText.Text = "Укажите название и текст сценария.";
                    return;
                }
                var parsed = IoTScenarioParser.Parse(source.Text);
                if (parsed.Errors.Count > 0)
                {
                    StatusText.Text = "Ошибка сценария: " + String.Join("; ", parsed.Errors);
                    return;
                }
                var model = IoTScenarioSemanticAnalyzer.Analyze(parsed);
                if (model.Rules.Count == 0)
                {
                    StatusText.Text = "В сценарии не найдено ни одного правила с действиями.";
                    return;
                }
                bool scenarioSaved = _marfaScenarioStore.Save(new StoredDeviceScenario {
                    Id = String.IsNullOrWhiteSpace(editingScenarioId) ? Guid.NewGuid().ToString("N") : editingScenarioId,
                    Title = title.Text.Trim(),
                    Source = source.Text,
                    SensorIds = model.Identifiers.ToList(),
                    Enabled = editingScenarioEnabled
                });
                if (!scenarioSaved) { StatusText.Text = "Не удалось сохранить сценарий на диск. Старые данные сохранены."; return; }
                MarfaCoreDiagnostics.Log("MARFA DSL scenario saved: " + title.Text.Trim() + ", rules=" + model.Rules.Count);
                editingScenarioId = null;
                editingScenarioEnabled = true;
                ShowDeviceScenarios();
                StatusText.Text = "Сценарий сохранён. Правил: " + model.Rules.Count + ".";
            };
            root.Children.Add(save);
            root.Children.Add(new TextBlock { Text = "Сохранённые сценарии", FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18", FontWeight = Windows.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 6) });
            var saved = _marfaScenarioStore.GetAll();
            if (saved.Count == 0)
                root.Children.Add(new TextBlock { Text = "Пока нет сценариев. Добавьте сценарий выше.", TextWrapping = TextWrapping.Wrap });
            foreach (var scenario in saved)
            {
                var row = new StackPanel { Margin = new Thickness(0, 4, 0, 8) };
                string scenarioId = scenario.Id;
                var enabled = new CheckBox { Content = scenario.Title, IsChecked = scenario.Enabled, FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16" };
                enabled.Checked += (sender, args) =>
                {
                    if (!_marfaScenarioStore.SetEnabled(scenarioId, true))
                    {
                        StatusText.Text = "Не удалось сохранить состояние сценария на диск.";
                        ShowDeviceScenarios();
                        return;
                    }
                    MarfaCoreDiagnostics.Log("MARFA scenario enabled: " + scenarioId);
                };
                enabled.Unchecked += (sender, args) =>
                {
                    if (!_marfaScenarioStore.SetEnabled(scenarioId, false))
                    {
                        StatusText.Text = "Не удалось сохранить состояние сценария на диск.";
                        ShowDeviceScenarios();
                        return;
                    }
                    MarfaCoreDiagnostics.Log("MARFA scenario disabled: " + scenarioId);
                };
                row.Children.Add(enabled);
                row.Children.Add(new TextBlock {
                    Text = scenario.Source, TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 153, 153, 153))
                });
                var scenarioParse = IoTScenarioParser.Parse(scenario.Source ?? "");
                var scenarioModel = IoTScenarioSemanticAnalyzer.Analyze(scenarioParse);
                row.Children.Add(new TextBlock {
                    Text = IoTScenarioSemanticAnalyzer.Summary(scenarioModel),
                    FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", Margin = new Thickness(0, 5, 0, 2)
                });
                row.Children.Add(new TextBlock {
                    Text = IoTScenarioSemanticAnalyzer.Tree(scenarioModel),
                    TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 153, 153, 153))
                });
                var edit = AndroidOutlinedButton("Изменить");
                edit.HorizontalAlignment = HorizontalAlignment.Left; edit.Margin = new Thickness(0, 4, 6, 0);
                edit.Click += (sender, args) =>
                {
                    editingScenarioId = scenarioId;
                    editingScenarioEnabled = scenario.Enabled;
                    title.Text = scenario.Title;
                    source.Text = scenario.Source;
                    save.Content = "Проверить и обновить сценарий";
                    StatusText.Text = "Редактирование сценария «" + scenario.Title + "».";
                };
                row.Children.Add(edit);
                var remove = AndroidOutlinedButton("Удалить");
                remove.HorizontalAlignment = HorizontalAlignment.Left; remove.Margin = new Thickness(0, 4, 0, 0);
                remove.Click += (sender, args) =>
                {
                    if (!_marfaScenarioStore.Delete(scenarioId))
                    {
                        StatusText.Text = "Не удалось удалить сценарий из хранилища.";
                        return;
                    }
                    ShowDeviceScenarios();
                    StatusText.Text = "Сценарий удалён.";
                };
                row.Children.Add(remove);
                root.Children.Add(new Border {
                    Background = new SolidColorBrush(Color.FromArgb(255, 31, 31, 31)),
                    CornerRadius = new CornerRadius(0), BorderThickness = new Thickness(1),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 51, 51, 51)),
                    Padding = new Thickness(10), Margin = new Thickness(0, 4, 0, 4), Child = row
                });
            }
            root.Children.Add(new TextBlock { Text = "Текущие отклонения сценариев", FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18", FontWeight = Windows.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 18, 0, 6) });
            var deviations = _marfaScenarioMonitor.Snapshot();
            if (deviations.Count == 0)
                root.Children.Add(new TextBlock { Text = "По сохранённым DSL-сценариям отклонений не обнаружено.", TextWrapping = TextWrapping.Wrap });
            foreach (var deviation in deviations)
                root.Children.Add(new TextBlock {
                    Text = deviation.Message,
                    TextWrapping = TextWrapping.Wrap,
                    Margin = new Thickness(0, 4, 0, 8),
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 190, 110))
                });

            var back = AndroidTextButton("Назад к Марфе");
            back.Margin = new Thickness(0, 12, 0, 0);
            back.Click += (sender, args) => ShowMarfa();
            root.Children.Add(back);
            DashboardHost.Children.Add(root);
            ApplyTextScaleToTree(root);
        }

        private bool IsMarfaAutoStartEnabled()
        {
            object value;
            return ApplicationData.Current.LocalSettings.Values.TryGetValue("marfa_auto_start", out value) &&
                value is bool && (bool)value;
        }

        private async Task<string> RecognizeMarfaOnceAsync()
        {
            await _marfaOneShotSemaphore.WaitAsync();
            try
            {
            if (_isSuspended) return "";
            if (_marfaSpeaking)
                throw new InvalidOperationException("Дождитесь окончания ответа Марфы перед разовым голосовым вводом.");
            var active = _marfaRecognizer;
            bool resumeContinuous = active != null && !_isSuspended;
            if (resumeContinuous)
            {
                _marfaOneShotCapture = true;
                try { await active.ContinuousRecognitionSession.StopAsync(); }
                catch (Exception ex)
                {
                    _marfaOneShotCapture = false;
                    MarfaCoreDiagnostics.Log("MARFA one-shot pause failed: " + ex.Message);
                    throw new InvalidOperationException("Не удалось приостановить постоянное прослушивание для разового ввода.", ex);
                }
            }

            try
            {
                using (var recognizer = new SpeechRecognizer(new Windows.Globalization.Language("ru-RU")))
                {
                    recognizer.Constraints.Add(new SpeechRecognitionTopicConstraint(
                        SpeechRecognitionScenario.Dictation, "marfa_manual_dictation"));
                    var compile = await recognizer.CompileConstraintsAsync();
                    if (compile.Status != SpeechRecognitionResultStatus.Success)
                        throw new InvalidOperationException("Не удалось подготовить русский речевой пакет: " + compile.Status);
                    // app-kitkat MANUAL mode has a hard 30-second capture
                    // timeout. Bound the system recognizer operation as well,
                    // otherwise a silent microphone can leave the UI stuck.
                    var recognitionOperation = recognizer.RecognizeAsync();
                    _marfaOneShotOperation = recognitionOperation;
                    // Close the race where suspension begins just before the
                    // one-shot operation is published to the lifecycle handler.
                    if (_isSuspended)
                    {
                        try { recognitionOperation.Cancel(); } catch { }
                    }
                    var recognitionTask = recognitionOperation.AsTask();
                    var completed = await Task.WhenAny(recognitionTask, Task.Delay(TimeSpan.FromSeconds(30)));
                    if (completed != recognitionTask)
                    {
                        try { recognitionOperation.Cancel(); } catch { }
                        MarfaCoreDiagnostics.Log("MARFA one-shot speech capture timed out after 30 seconds.");
                        return "";
                    }
                    var result = await recognitionTask;
                    if (_isSuspended || result == null || result.Status != SpeechRecognitionResultStatus.Success)
                        return "";
                    return (result.Text ?? "").Trim();
                }
            }
            catch (OperationCanceledException)
            {
                // App suspension cancels the UWP one-shot operation. Treat it
                // as an interrupted capture, not as a user-visible recognition
                // failure; the lifecycle handler owns the continuous restart.
                return "";
            }
            finally
            {
                _marfaOneShotOperation = null;
                if (resumeContinuous && active != null &&
                    Object.ReferenceEquals(_marfaRecognizer, active) && !_isSuspended)
                {
                    // StopAsync may raise Completed while _marfaOneShotCapture is
                    // true, so that handler deliberately skips its normal restart.
                    // Therefore this explicit resume must have its own retry loop;
                    // a single transient StartAsync failure would otherwise leave
                    // Marfa permanently silent after manual capture.
                    bool resumedContinuous = false;
                    for (int attempt = 1; attempt <= 4; attempt++)
                    {
                        if (!Object.ReferenceEquals(_marfaRecognizer, active) ||
                            _isSuspended || !_marfaOneShotCapture)
                            break;
                        if (attempt > 1)
                            await Task.Delay(TimeSpan.FromMilliseconds(1200 * attempt));
                        try
                        {
                            await active.ContinuousRecognitionSession.StartAsync();
                            resumedContinuous = true;
                            MarfaCoreDiagnostics.Log("MARFA continuous recognition resumed after one-shot capture; attempt=" + attempt);
                            break;
                        }
                        catch (Exception ex)
                        {
                            MarfaCoreDiagnostics.Log("MARFA continuous recognition resume after one-shot failed; attempt=" + attempt + ": " + ex.Message);
                            if (attempt == 4 && Object.ReferenceEquals(_marfaRecognizer, active) &&
                                !_isSuspended && _marfaOutput != null)
                                _marfaOutput.Text = "Марфа: не удалось возобновить прослушивание после ручного ввода. Перезапустите Марфу.";
                        }
                    }
                    if (!resumedContinuous && Object.ReferenceEquals(_marfaRecognizer, active) && !_isSuspended)
                        await RetireMarfaRecognizerAfterRecoveryFailureAsync(active,
                            "Марфа: не удалось восстановить прослушивание после ручного ввода. Запустите Марфу снова.");
                }
                // Keep Completed-handler auto-restart suppressed until restart
                // has either succeeded or the dead recognizer has been retired.
                _marfaOneShotCapture = false;
            }
            }
            finally { _marfaOneShotSemaphore.Release(); }
        }

        private async Task StartMarfaContinuousAsync(TextBlock output)
        {
            // Publish the start request before checking suspension so the
            // lifecycle callback cannot miss a start in the check/increment gap.
            System.Threading.Interlocked.Increment(ref _marfaStartRequests);
            if (_isSuspended)
            {
                System.Threading.Interlocked.Decrement(ref _marfaStartRequests);
                return;
            }
            await _marfaStartSemaphore.WaitAsync();
            try
            {
                if (_isSuspended || _marfaRecognizer != null) return;
            var recognizer = new SpeechRecognizer(new Windows.Globalization.Language("ru-RU"));
            try
            {
            recognizer.Constraints.Add(new SpeechRecognitionTopicConstraint(SpeechRecognitionScenario.Dictation, "marfa_dictation"));
            var compile = await recognizer.CompileConstraintsAsync();
            if (compile.Status != SpeechRecognitionResultStatus.Success)
                throw new InvalidOperationException("Не удалось подготовить русский речевой пакет: " + compile.Status);
            if (_isSuspended)
                throw new OperationCanceledException("Марфа: запуск распознавания отменён приостановкой приложения.");

            recognizer.ContinuousRecognitionSession.AutoStopSilenceTimeout = TimeSpan.FromMinutes(1);
            recognizer.StateChanged += (sender, args) =>
            {
                // Android cancels its command timeout in onBeginningOfSpeech.
                // UWP delivers the final dictation result only after processing,
                // so remember that speech started while the follow-up window
                // was still open.
                if (args.State == SpeechRecognizerState.SpeechDetected &&
                    DateTimeOffset.UtcNow <= _marfaWakeUntil)
                    System.Threading.Interlocked.Exchange(ref _marfaWakeCaptureStarted, 1);
            };
            recognizer.ContinuousRecognitionSession.ResultGenerated += async (sender, args) =>
            {
                if (_marfaSpeaking || _isSuspended ||
                    !Object.ReferenceEquals(_marfaRecognizer, recognizer)) return;
                string phrase = args.Result == null ? "" : args.Result.Text;
                if (String.IsNullOrWhiteSpace(phrase)) return;
                // Stop must interrupt an ACK wait even while the previous result
                // owns the serialized dialogue gate. Process its dialogue effects
                // later, but invalidate pending command tickets immediately.
                if (IsMarfaStopPhrase(phrase))
                {
                    System.Threading.Interlocked.Increment(ref _marfaCommandSequenceGeneration);
                }
                await _marfaResultSemaphore.WaitAsync();
                int resultGateReleased = 0;
                try
                {
                    await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
                    {
                        try
                        {
                            // A callback can be queued before StopAsync and run
                            // after a replacement recognizer has started. Do not
                            // let a stale phrase mutate the new dialogue context.
                            if (!_isSuspended && Object.ReferenceEquals(_marfaRecognizer, recognizer))
                                await HandleMarfaRecognizedTextAsync(phrase, output);
                        }
                        finally
                        {
                            if (System.Threading.Interlocked.Exchange(ref resultGateReleased, 1) == 0)
                                _marfaResultSemaphore.Release();
                        }
                    });
                }
                catch
                {
                    // Release only if the dispatched callback never released it.
                    if (System.Threading.Interlocked.Exchange(ref resultGateReleased, 1) == 0)
                        _marfaResultSemaphore.Release();
                    throw;
                }
            };
            recognizer.ContinuousRecognitionSession.Completed += async (sender, args) =>
            {
                MarfaCoreDiagnostics.Log("MARFA speech session completed: " + args.Status);
                await Dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
                {
                    // UWP ends continuous dictation after its silence timeout.
                    // Restart only if the user still has Marfa enabled.
                    if (_marfaRecognizer != recognizer || _isSuspended || _marfaSpeaking || _marfaSpeechPaused || _marfaOneShotCapture) return;
                    // Android's audio worker recreates the capture session from
                    // its finally block while capture is still desired. UWP's
                    // Completed event is the equivalent recovery boundary; retry
                    // transient StartAsync failures instead of silently losing wake-word.
                    for (int attempt = 1; attempt <= 4; attempt++)
                    {
                        if (_marfaRecognizer != recognizer || _isSuspended ||
                            _marfaSpeaking || _marfaSpeechPaused || _marfaOneShotCapture)
                            return;
                        if (attempt > 1)
                            await Task.Delay(TimeSpan.FromMilliseconds(1200 * attempt));
                        try
                        {
                            await recognizer.ContinuousRecognitionSession.StartAsync();
                            MarfaCoreDiagnostics.Log("MARFA continuous speech session restarted; attempt=" + attempt);
                            return;
                        }
                        catch (Exception ex)
                        {
                            MarfaCoreDiagnostics.Log("MARFA speech restart failed; attempt=" + attempt + ": " + ex.Message);
                        }
                    }
                    if (_marfaRecognizer == recognizer && !_isSuspended)
                    {
                        // Clear a dead session so StartMarfaContinuousAsync permits manual recovery.
                        await _marfaStartSemaphore.WaitAsync();
                        try
                        {
                            if (Object.ReferenceEquals(_marfaRecognizer, recognizer) && !_isSuspended)
                            {
                                _marfaRecognizer = null;
                                _marfaWakeUntil = DateTimeOffset.MinValue;
                                System.Threading.Interlocked.Exchange(ref _marfaWakeCaptureStarted, 0);
                                recognizer.Dispose();
                                output.Text = "Марфа: прослушивание потеряно. Можно запустить Марфу снова.";
                                MarfaCoreDiagnostics.Log("MARFA continuous recognition recovery exhausted after four attempts; recognizer disposed and restart enabled.");
                            }
                        }
                        finally { _marfaStartSemaphore.Release(); }
                    }
                });
            };

            _marfaRecognizer = recognizer;
            System.Threading.Interlocked.Increment(ref _marfaCommandSequenceGeneration);
            _marfaWakeUntil = DateTimeOffset.MinValue;
            System.Threading.Interlocked.Exchange(ref _marfaWakeCaptureStarted, 0);
            for (int attempt = 1; attempt <= 4; attempt++)
            {
                if (_isSuspended)
                    throw new OperationCanceledException("Марфа: запуск распознавания отменён приостановкой приложения.");
                try
                {
                    await recognizer.ContinuousRecognitionSession.StartAsync();
                    output.Text = "Марфа слушает. Скажите «Марфа».";
                    MarfaCoreDiagnostics.Log("MARFA continuous speech recognition started (ru-RU); attempt=" + attempt);
                    return;
                }
                catch (Exception startError)
                {
                    MarfaCoreDiagnostics.Log("MARFA initial speech start failed; attempt=" + attempt + ": " + startError.Message);
                    if (attempt == 4) throw;
                    await Task.Delay(TimeSpan.FromMilliseconds(1200 * attempt));
                }
            }
            }
            catch
            {
                if (Object.ReferenceEquals(_marfaRecognizer, recognizer)) _marfaRecognizer = null;
                try { recognizer.Dispose(); } catch { }
                throw;
            }
            }
            finally
            {
                System.Threading.Interlocked.Decrement(ref _marfaStartRequests);
                _marfaStartSemaphore.Release();
            }
        }

        private async Task StopMarfaContinuousAsync()
        {
            await _marfaStartSemaphore.WaitAsync();
            try
            {
            var recognizer = _marfaRecognizer;
            _marfaRecognizer = null;
            _marfaWakeUntil = DateTimeOffset.MinValue;
            System.Threading.Interlocked.Exchange(ref _marfaWakeCaptureStarted, 0);
            _marfaSpeechPaused = false;
            if (recognizer != null)
            {
                try { await recognizer.ContinuousRecognitionSession.StopAsync(); } catch { }
                recognizer.Dispose();
            }
            }
            finally { _marfaStartSemaphore.Release(); }
        }

        private async Task RetireMarfaRecognizerAfterRecoveryFailureAsync(SpeechRecognizer recognizer, string reason)
        {
            await _marfaStartSemaphore.WaitAsync();
            try
            {
                if (recognizer != null && Object.ReferenceEquals(_marfaRecognizer, recognizer) && !_isSuspended)
                {
                    _marfaRecognizer = null;
                    _marfaWakeUntil = DateTimeOffset.MinValue;
                    System.Threading.Interlocked.Exchange(ref _marfaWakeCaptureStarted, 0);
                    try { recognizer.Dispose(); } catch { }
                    if (_marfaOutput != null) _marfaOutput.Text = reason;
                    MarfaCoreDiagnostics.Log("MARFA recognizer retired after recovery exhaustion: " + reason);
                }
            }
            finally { _marfaStartSemaphore.Release(); }
        }

        private async Task HandleMarfaRecognizedTextAsync(string phrase, TextBlock output)
        {
            if (_isSuspended) return;
            // Stop is a control-plane action: process it even while a Marfa command
            // owns the dialogue gate, but never let it cancel panel/scenario work.
            if (TryHandleMarfaStop(phrase, output))
            {
                if (!_marfaProcessing && !String.IsNullOrWhiteSpace(output.Text))
                    await SpeakMarfaAsync(output.Text);
                return;
            }
            // UWP Dictation stays continuous. Ignore other callbacks while an
            // accepted command is executing (except its explicit yes/no state).
            if (_marfaProcessing && !_marfaAwaitingVoiceConfirmation)
            {
                MarfaCoreDiagnostics.Log("MARFA ignored recognition while command execution is in progress: " + phrase);
                return;
            }
            if (_marfaAwaitingVoiceConfirmation)
            {
                string confirmation = NormalizeVoicePhrase(phrase);
                bool? answer = null;
                // Rejections must win over positive verb tokens: "не выполняй"
                // contains "выполняй" and must never be treated as approval.
                string actionNegation = @"\bне\s+(?:(?:надо|нужно|следует)\s+)?(?:делай(?:те)?|делать|выполняй(?:те)?|выполнять|сохраняй(?:те)?|сохранять|создавай(?:те)?|создавать|создай(?:те)?|создать|открой(?:те)?|открывай(?:те)?|открыть|открывать|закрой(?:те)?|закрывай(?:те)?|закрыть|закрывать|включи(?:те)?|включай(?:те)?|включить|включать|выключи(?:те)?|выключай(?:те)?|выключить|выключать|вруби(?:те)?|врубить|выруби(?:те)?|вырубить|запусти(?:те)?|запустить|останови(?:те)?|остановить|погаси(?:те)?|погасить|распахни(?:те)?|распахнуть|подними(?:те)?|поднять|опусти(?:те)?|опустить)\b";
                bool rejected = _marfaConfirmationIsSmartRule
                    ? System.Text.RegularExpressions.Regex.IsMatch(confirmation,
                        @"^\s*нет\b|\b(отмена|отменить)\b|\bне\s+(?:сохраняй|сохранять|создавай|создавать|создай|создать|надо|нужно)\b|" + actionNegation)
                    : System.Text.RegularExpressions.Regex.IsMatch(confirmation,
                        @"^\s*(?:нет|отмена|отменить|стоп)\s*$|\b(?:отмен\w*|не\s+надо|не\s+давай|не\s+делай|не\s+выполняй)\b|" + actionNegation);
                bool accepted = _marfaConfirmationIsSmartRule
                    ? System.Text.RegularExpressions.Regex.IsMatch(confirmation,
                        @"^\s*(?:да|сохрани|сохранить|подтверждаю|верно|правильно|согласен|согласна)[.!?\s]*$")
                    : (System.Text.RegularExpressions.Regex.IsMatch(confirmation,
                        @"^\s*(?:да|давай|выполняй|выполни|подтверждаю|верно|точно|сделай|согласен|согласна)[.!?\s]*$") ||
                        confirmation.Contains("давай"));
                if (rejected) answer = false;
                else if (accepted) answer = true;
                if (answer.HasValue)
                {
                    _marfaVoiceConfirmation = answer.Value;
                    if (_marfaOutput != null)
                        _marfaOutput.Text = answer.Value ? "Голосовое подтверждение получено." : "Команда отменена голосом.";
                    _marfaActiveDialog?.Hide();
                }
                else if (!_marfaConfirmationIsSmartRule && _marfaConfirmationAllowsRefinement)
                {
                    // Android feeds a non yes/no utterance back into the pending
                    // command engine. Keep its dialogue context and replace the
                    // old pending command only after a new CONTROL is parsed.
                    _marfaVoiceConfirmationRefinement = phrase == null ? "" : phrase.Trim();
                    MarfaCoreDiagnostics.Log("MARFA confirmation refinement received: " + _marfaVoiceConfirmationRefinement);
                    _marfaActiveDialog?.Hide();
                }
                else MarfaCoreDiagnostics.Log("MARFA ignored non-confirmation while awaiting yes/no: " + phrase);
                return;
            }
            if (_marfaProcessing) return;
            string normalized = NormalizeVoicePhrase(phrase);
            string[] words = normalized.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int wakeIndex = Array.FindIndex(words, word =>
                word == "марфа" || word == "марфу" || word == "марфе" ||
                word == "марфой" || word == "марфы" || word == "марф");
            string command = "";
            if (wakeIndex >= 0)
            {
                // Match Android Vosk: accept inflected forms and locate the
                // wake word anywhere in the recognized phrase.
                command = String.Join(" ", words.Skip(wakeIndex + 1)).Trim();
                if (command.Length == 0)
                {
                    // Android starts its 10-second command capture after the
                    // "Слушаю" utterance has finished. Start the UWP follow-up
                    // window at the same point, not before TTS playback.
                    _marfaWakeUntil = DateTimeOffset.MinValue;
                    System.Threading.Interlocked.Exchange(ref _marfaWakeCaptureStarted, 0);
                    output.Text = "Распознано: «" + phrase + "». Марфа слушает команду.";
                    await SpeakMarfaAsync("Слушаю");
                    if (!_isSuspended && _marfaRecognizer != null)
                        _marfaWakeUntil = DateTimeOffset.UtcNow.AddSeconds(10);
                    return;
                }
            }
            else if (DateTimeOffset.UtcNow <= _marfaWakeUntil ||
                System.Threading.Interlocked.Exchange(ref _marfaWakeCaptureStarted, 0) == 1)
            {
                // Accept a phrase whose speech began inside the follow-up
                // window even when final recognition completed after its deadline.
                command = normalized;
            }
            else
            {
                MarfaCoreDiagnostics.Log("MARFA ignored speech without wake word: " + phrase);
                return;
            }

            _marfaWakeUntil = DateTimeOffset.MinValue;
            // Consume any speech-start latch for this utterance so it cannot
            // accidentally authorize the next unrelated utterance.
            System.Threading.Interlocked.Exchange(ref _marfaWakeCaptureStarted, 0);
            if (String.IsNullOrWhiteSpace(command)) return;
            _marfaFollowUpPending = false;
            _marfaProcessing = true;
            try
            {
                output.Text = "Распознано: «" + phrase + "»";
                if (IsLikelyContextualMarfaCommand(command))
                    await SpeakMarfaAsync(MarfaContextAcknowledgement(command));
                await ExecuteTrainedVoiceCommandAsync(command, output);
                // Only a genuine parser clarification opens a short follow-up
                // window. Ordinary completed commands must require the wake word.
                bool openFollowUpWindow = _marfaFollowUpPending;
                _marfaFollowUpPending = false;
                _marfaWakeUntil = DateTimeOffset.MinValue;
                string response = output.Text ?? "";
                int lastLine = response.LastIndexOf('\n');
                string spokenReply = (lastLine >= 0 ? response.Substring(lastLine + 1) : response).Trim();
                if (!String.IsNullOrWhiteSpace(spokenReply))
                    await SpeakMarfaAsync(spokenReply);
                // Android starts its follow-up capture after TTS completes.
                // Do not spend the 15-second clarification window speaking.
                System.Threading.Interlocked.Exchange(ref _marfaWakeCaptureStarted, 0);
                _marfaWakeUntil = openFollowUpWindow && !_isSuspended && _marfaRecognizer != null
                    ? DateTimeOffset.UtcNow.AddSeconds(15)
                    : DateTimeOffset.MinValue;
            }
            finally { _marfaProcessing = false; }
        }

        private async Task<bool> ShowMarfaConfirmationAsync(ContentDialog dialog, TextBlock output, bool isSmartRule = false, bool allowRefinement = false)
        {
            _marfaConfirmationIsSmartRule = isSmartRule;
            _marfaConfirmationAllowsRefinement = allowRefinement;
            _marfaVoiceConfirmationRefinement = null;
            _marfaActiveDialog = dialog;
            _marfaVoiceConfirmation = null;
            _marfaAwaitingVoiceConfirmation = true;
            if (output != null) output.Text += "\nСкажите «да» для подтверждения или «нет» для отмены.";
            try
            {
                await SpeakMarfaAsync("Скажите да для подтверждения или нет для отмены.");
                // Suspending can interrupt TTS before the ContentDialog is shown.
                // Do not open a new modal dialog while the app is being suspended;
                // SMART_RULE remains persisted and is presented again on resume.
                if (_isSuspended) return false;
                // Android's MANUAL confirmation capture is bounded to 30 seconds.
                // Keep the UWP dialog from waiting forever when no answer arrives.
                var dialogTask = ShowAndroidDialogAsync(dialog);
                var completed = await Task.WhenAny(dialogTask, Task.Delay(TimeSpan.FromSeconds(30)));
                if (completed != dialogTask)
                {
                    try { dialog.Hide(); } catch { }
                    try { await dialogTask; } catch { }
                    if (output != null) output.Text += "\nВремя ожидания подтверждения истекло. Команда не выполнена.";
                    MarfaCoreDiagnostics.Log("MARFA voice confirmation timed out after 30 seconds.");
                    return false;
                }
                var result = await dialogTask;
                // Suspension invalidates every pending confirmation, even if a
                // Primary result races with the lifecycle callback.
                return !_isSuspended &&
                    (result == ContentDialogResult.Primary || _marfaVoiceConfirmation == true);
            }
            finally
            {
                _marfaAwaitingVoiceConfirmation = false;
                _marfaConfirmationIsSmartRule = false;
                _marfaConfirmationAllowsRefinement = false;
                _marfaActiveDialog = null;
                _marfaVoiceConfirmation = null;
            }
        }

        private void CompleteMarfaSpeechPlayback(bool completed)
        {
            _marfaSpeaking = false;
            var playback = _marfaSpeechPlaybackCompletion;
            _marfaSpeechPlaybackCompletion = null;
            if (playback != null) playback.TrySetResult(completed);
        }

        private static string EscapeXmlText(string value)
        {
            return (value ?? "").Replace("&", "&amp;").Replace("<", "&lt;")
                .Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
        }

        private async Task SpeakMarfaAsync(string text)
        {
            if (_isSuspended) return;
            int requestedGeneration = System.Threading.Interlocked.CompareExchange(ref _marfaSpeechGeneration, 0, 0);
            await _marfaTtsSemaphore.WaitAsync();
            try
            {
            if (_isSuspended || requestedGeneration !=
                System.Threading.Interlocked.CompareExchange(ref _marfaSpeechGeneration, 0, 0)) return;
            var recognizer = _marfaRecognizer;
            bool pauseRecognition = recognizer != null && !_isSuspended;
            try
            {
                if (pauseRecognition)
                {
                    // Android pauses decoding while TTS speaks. UWP cannot keep
                    // a decoder draining discarded frames, so stop the system
                    // session and restart it after playback to avoid hearing
                    // Marfa's own voice as a user command.
                    _marfaSpeaking = true;
                    try
                    {
                        await recognizer.ContinuousRecognitionSession.StopAsync();
                        _marfaSpeechPaused = true;
                        MarfaCoreDiagnostics.Log("MARFA recognition paused for TTS playback.");
                    }
                    catch (Exception pauseError)
                    {
                        MarfaCoreDiagnostics.Log("MARFA recognition pause failed; TTS playback aborted to prevent self-recognition: " + pauseError.Message);
                        // Never play through the microphone when we cannot prove
                        // that the recognizer session has stopped.
                        return;
                    }
                }

                object saved;
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue("marfa_voice_rate", out saved))
                {
                    double parsedRate;
                    if (Double.TryParse(Convert.ToString(saved, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out parsedRate))
                        _marfaSpeechRate = Math.Max(0.75, Math.Min(1.15, parsedRate));
                }
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue("marfa_voice_pitch", out saved))
                {
                    double parsedPitch;
                    if (Double.TryParse(Convert.ToString(saved, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out parsedPitch))
                        _marfaSpeechPitch = Math.Max(0.85, Math.Min(1.25, parsedPitch));
                }
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue("marfa_voice_id", out saved))
                    _marfaVoiceId = Convert.ToString(saved) ?? "";
                if (_marfaSynthesizer == null) _marfaSynthesizer = new SpeechSynthesizer();
                var voice = SpeechSynthesizer.AllVoices.FirstOrDefault(v =>
                    !String.IsNullOrWhiteSpace(_marfaVoiceId) && v.Id == _marfaVoiceId) ??
                    SpeechSynthesizer.AllVoices.FirstOrDefault(v => v.Language.StartsWith("ru", StringComparison.OrdinalIgnoreCase));
                if (voice != null) _marfaSynthesizer.Voice = voice;
                if (_marfaAudio == null) return;
                string rate = Math.Round(_marfaSpeechRate * 100).ToString(CultureInfo.InvariantCulture) + "%";
                string pitch = Math.Round(_marfaSpeechPitch * 100).ToString(CultureInfo.InvariantCulture) + "%";
                // Android MarfaVoiceService converts known emoji into Russian words
                // before TTS. Apply the same speech-only transformation on UWP;
                // keep the original text untouched in the UI and command store.
                string speechText = EmojiSemanticText.ForSpeech(text ?? "");
                string escaped = EscapeXmlText(speechText);
                string language = voice == null ? "ru-RU" : voice.Language;
                string ssml = "<speak version='1.0' xmlns='http://www.w3.org/2001/10/synthesis' xml:lang='" +
                    EscapeXmlText(language) + "'><prosody rate='" + rate +
                    "' pitch='" + pitch + "'>" + escaped + "</prosody></speak>";
                _marfaSpeaking = true;
                Windows.Media.SpeechSynthesis.SpeechSynthesisStream stream;
                try { stream = await _marfaSynthesizer.SynthesizeSsmlToStreamAsync(ssml); }
                catch { stream = await _marfaSynthesizer.SynthesizeTextToStreamAsync(speechText); }

                // Synthesis is asynchronous and may finish after STOP invalidated
                // this utterance. Do not start stale audio after cancellation.
                if (_isSuspended || requestedGeneration !=
                    System.Threading.Interlocked.CompareExchange(ref _marfaSpeechGeneration, 0, 0)) return;
                var playback = new TaskCompletionSource<bool>();
                _marfaSpeechPlaybackCompletion = playback;
                _marfaAudio.SetSource(stream, stream.ContentType);
                _marfaAudio.Play();
                var finished = await Task.WhenAny(playback.Task, Task.Delay(TimeSpan.FromSeconds(30)));
                if (finished != playback.Task)
                {
                    if (Object.ReferenceEquals(_marfaSpeechPlaybackCompletion, playback))
                    {
                        _marfaSpeechPlaybackCompletion = null;
                        _marfaSpeaking = false;
                        _marfaAudio.Stop();
                    }
                    MarfaCoreDiagnostics.Log("MARFA TTS playback timed out.");
                }
                else if (!await playback.Task)
                {
                    MarfaCoreDiagnostics.Log("MARFA TTS playback failed.");
                }
            }
            catch (Exception ex)
            {
                MarfaCoreDiagnostics.Log("MARFA TTS error: " + ex.Message);
            }
            finally
            {
                _marfaSpeaking = false;
                if (_marfaSpeechPaused)
                {
                    bool resumedAfterTts = false;
                    if (recognizer != null && Object.ReferenceEquals(_marfaRecognizer, recognizer) && !_isSuspended)
                    {
                        // Keep _marfaSpeechPaused true while retrying. Completed
                        // can arrive late from the intentional StopAsync; it must
                        // not race this explicit recovery with a second StartAsync.
                        for (int attempt = 1; attempt <= 4; attempt++)
                        {
                            if (_marfaRecognizer != recognizer || _isSuspended ||
                                _marfaSpeaking || _marfaOneShotCapture)
                                break;
                            if (attempt > 1)
                                await Task.Delay(TimeSpan.FromMilliseconds(1200 * attempt));
                            try
                            {
                                await recognizer.ContinuousRecognitionSession.StartAsync();
                                resumedAfterTts = true;
                                MarfaCoreDiagnostics.Log("MARFA recognition resumed after TTS; attempt=" + attempt);
                                break;
                            }
                            catch (Exception resumeError)
                            {
                                MarfaCoreDiagnostics.Log("MARFA recognition resume failed; attempt=" + attempt + ": " + resumeError.Message);
                            }
                        }
                        if (!resumedAfterTts && Object.ReferenceEquals(_marfaRecognizer, recognizer) && !_isSuspended)
                            await RetireMarfaRecognizerAfterRecoveryFailureAsync(recognizer,
                                "Марфа: не удалось восстановить прослушивание после ответа. Запустите Марфу снова.");
                    }
                    _marfaSpeechPaused = false;
                }
            }
            }
            finally { _marfaTtsSemaphore.Release(); }
        }

        private IList<MarfaDevice> BuildMarfaDeviceSnapshot()
        {
            var result = new List<MarfaDevice>();
            foreach (var source in _dashboardSnapshot.Devices)
            {
                var device = new MarfaDevice { Id = source.Id, Name = source.Name, Online = source.Online };
                foreach (var item in source.Widgets)
                {
                    MarfaWidgetType type;
                    if (!Enum.TryParse(item.Type ?? "", true, out type)) type = MarfaWidgetType.VALUE;
                    device.Widgets.Add(new MarfaWidgetState
                    {
                        Id = item.Id, Title = item.Title, Type = type, Value = item.Value,
                        Unit = item.Unit, Page = item.Page, Order = item.Order,
                        DefinitionName = item.DefinitionName, ConfigJson = item.ConfigJson,
                        LastUpdated = item.LastUpdatedUnixMs
                    });
                }
                result.Add(device);
            }
            return result;
        }

        private bool PersistPendingMarfaSmartRule(LocalCommandResult rule)
        {
            if (rule == null || rule.Action != LocalCommandAction.SMART_RULE) return false;
            try
            {
                string serialized = Newtonsoft.Json.JsonConvert.SerializeObject(rule);
                if (serialized.Length > 6000)
                {
                    MarfaCoreDiagnostics.Log("MARFA pending smart rule was not saved: it exceeds the safe LocalSettings value limit; existing recovery data was preserved.");
                    return false;
                }
                ApplicationData.Current.LocalSettings.Values[MarfaPendingSmartRuleKey] = serialized;
                MarfaCoreDiagnostics.Log("MARFA pending smart rule persisted for restart recovery.");
                return true;
            }
            catch (Exception ex)
            {
                MarfaCoreDiagnostics.Log("MARFA pending smart rule persistence failed: " + ex.Message);
                return false;
            }
        }

        private LocalCommandResult RestorePendingMarfaSmartRule()
        {
            try
            {
                object raw;
                if (!ApplicationData.Current.LocalSettings.Values.TryGetValue(MarfaPendingSmartRuleKey, out raw))
                    return null;
                var json = raw as string;
                if (String.IsNullOrWhiteSpace(json)) return null;
                var rule = Newtonsoft.Json.JsonConvert.DeserializeObject<LocalCommandResult>(json);
                if (rule == null || rule.Action != LocalCommandAction.SMART_RULE ||
                    String.IsNullOrWhiteSpace(rule.ConditionWidgetId) ||
                    String.IsNullOrWhiteSpace(rule.ActionWidgetId))
                {
                    ClearPendingMarfaSmartRule();
                    MarfaCoreDiagnostics.Log("MARFA discarded invalid persisted pending smart rule.");
                    return null;
                }
                MarfaCoreDiagnostics.Log("MARFA restored pending smart rule after app restart.");
                return rule;
            }
            catch (Exception ex)
            {
                ClearPendingMarfaSmartRule();
                MarfaCoreDiagnostics.Log("MARFA pending smart rule restore failed: " + ex.Message);
                return null;
            }
        }

        private void ClearPendingMarfaSmartRule()
        {
            _marfaPendingSmartRule = null;
            try { ApplicationData.Current.LocalSettings.Values.Remove(MarfaPendingSmartRuleKey); }
            catch (Exception ex) { MarfaCoreDiagnostics.Log("MARFA pending smart rule cleanup failed: " + ex.Message); }
        }

        private async Task ResumePendingMarfaSmartRuleAsync(TextBlock output)
        {
            if (_marfaPendingSmartRule == null || _marfaPendingSmartRuleResumeRunning ||
                _isSuspended || _marfaRecognizer == null) return;
            _marfaPendingSmartRuleResumeRunning = true;
            try
            {
                var pending = _marfaPendingSmartRule;
                output.Text += "\nВосстановлено ожидающее правило: " + pending.Reply;
                var dialog = new ContentDialog
                {
                    Title = "Продолжить сохранение сценария Марфы?",
                    Content = pending.Reply,
                    PrimaryButtonText = "Сохранить",
                    SecondaryButtonText = "Отмена"
                };
                if (!await ShowMarfaConfirmationAsync(dialog, output, true))
                {
                    if (_isSuspended) return;
                    ClearPendingMarfaSmartRule();
                    output.Text += "\nСоздание сценария отменено.";
                    return;
                }
                if (_isSuspended) return;
                // Keep the durable pending record until every scenario has
                // been persisted. Deterministic scenario IDs make retries idempotent.
                if (await SavePendingMarfaSmartRuleAsync(pending, output))
                    ClearPendingMarfaSmartRule();
                else
                    output.Text += "\nОжидающее правило сохранено для повторной попытки.";
            }
            finally { _marfaPendingSmartRuleResumeRunning = false; }
        }

        private static string BuildMarfaSmartRuleScenarioId(LocalCommandResult rule)
        {
            string identity = String.Join("|", new[]
            {
                rule.ConditionDeviceId ?? "", rule.ConditionWidgetId ?? "",
                rule.ConditionOperator ?? "",
                rule.ConditionThreshold.ToString(CultureInfo.InvariantCulture),
                rule.ActionDeviceId ?? "", rule.ActionWidgetId ?? "", rule.ActionValue ?? ""
            });
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(identity));
                return "marfa-" + BitConverter.ToString(hash).Replace("-", "").Substring(0, 32).ToLowerInvariant();
            }
        }

        private Task<bool> SavePendingMarfaSmartRuleAsync(LocalCommandResult parsed, TextBlock output)
        {
            if (_isSuspended) return Task.FromResult(false);
            var smartRules = parsed.SubResults != null && parsed.SubResults.Count > 0
                ? parsed.SubResults.Where(x => x.Action == LocalCommandAction.SMART_RULE).ToList()
                : new List<LocalCommandResult> { parsed };
            if (smartRules.Count == 0)
            {
                output.Text += "\nНе найдено ни одного правила для сохранения.";
                return Task.FromResult(false);
            }

            int saved = 0;
            int failed = 0;
            foreach (var smartRule in smartRules)
            {
                bool ok = _scenarioStore.Save(new AutomationScenario
                {
                    Id = BuildMarfaSmartRuleScenarioId(smartRule),
                    Title = "Марфа: " + ((smartRule.Reply ?? "").StartsWith("Поняла правило: ", StringComparison.Ordinal)
                        ? smartRule.Reply.Substring("Поняла правило: ".Length) : smartRule.Reply),
                    Message = smartRule.Reply,
                    Enabled = true,
                    NotificationEnabled = true,
                    ActionType = "MQTT_CONTROL",
                    Conditions = new List<AutomationCondition>
                    {
                        new AutomationCondition
                        {
                            WidgetId = smartRule.ConditionWidgetId,
                            Operator = smartRule.ConditionOperator,
                            Threshold = smartRule.ConditionThreshold,
                            Connector = "AND"
                        }
                    },
                    Actions = new List<AutomationAction>
                    {
                        new AutomationAction
                        {
                            DeviceId = smartRule.ActionDeviceId,
                            WidgetId = smartRule.ActionWidgetId,
                            Value = smartRule.ActionValue
                        }
                    }
                });
                if (ok)
                {
                    saved++;
                    _scenarioStore.PrimeScenarioFromDevices(
                        BuildMarfaSmartRuleScenarioId(smartRule), _dashboardSnapshot.Devices);
                }
                else failed++;
            }

            output.Text += "\nСценариев сохранено: " + saved + " из " + smartRules.Count + ".";
            if (failed > 0)
            {
                output.Text += " Не удалось записать " + failed +
                    ". Подтверждение сохранено; повторите попытку после освобождения памяти.";
                MarfaCoreDiagnostics.Log("MARFA smart-rule commit incomplete; pending confirmation retained saved=" +
                    saved + " failed=" + failed);
                return Task.FromResult(false);
            }

            output.Text += " Марфа будет отслеживать условия по данным ESP32.";
            MarfaCoreDiagnostics.Log("MARFA smart-rule commit complete; saved=" + saved);
            return Task.FromResult(true);
        }

        private async Task ExecuteNaturalMarfaCommandAsync(string recognizedText, TextBlock output)
        {
            int sequenceGeneration = System.Threading.Interlocked.CompareExchange(ref _marfaCommandSequenceGeneration, 0, 0);
            var parsed = _marfaCommandEngine.Parse(recognizedText, BuildMarfaDeviceSnapshot());
            _marfaLastNaturalAction = parsed.Action;
            _marfaFollowUpPending = parsed.Action == LocalCommandAction.CLARIFY;
            output.Text += "\n" + parsed.Reply;
            // Keep the user's original targets outside the CONTROL block because
            // delayed queue creation happens later in this method.
            var requestedActions = (parsed.ActionItems ?? new List<LocalCommandActionItem>())
                .Select(action => new LocalCommandActionItem
                {
                    DeviceId = action.DeviceId, WidgetId = action.WidgetId, Value = action.Value
                }).ToList();

            if (parsed.Action == LocalCommandAction.CONTROL && parsed.ActionItems != null && parsed.ActionItems.Count > 0)
            {
                var scenarioPlan = IoTScenarioCommandPlanner.Plan(
                    requestedActions,
                    BuildMarfaDeviceSnapshot(),
                    _marfaScenarioStore.GetAll());
                parsed.ScenarioPlan = scenarioPlan;
                if (!String.IsNullOrWhiteSpace(scenarioPlan.BlockedReason))
                {
                    output.Text += "\nКоманда остановлена: " + scenarioPlan.BlockedReason;
                    MarfaCoreDiagnostics.Log("MARFA scenario planner blocked command: " + scenarioPlan.BlockedReason);
                    return;
                }
                if (scenarioPlan.Actions != null && scenarioPlan.Actions.Count > 0)
                    parsed.ActionItems = scenarioPlan.Actions;
                if (scenarioPlan.Prerequisites != null && scenarioPlan.Prerequisites.Count > 0)
                {
                    output.Text += "\nПодготовка режима: " +
                        String.Join("; ", scenarioPlan.Prerequisites.Select(x => x.Reason));
                }
            }

            if (parsed.Action == LocalCommandAction.SMART_RULE)
            {
                // Never offer confirmation for a rule that cannot survive app
                // suspension/restart. Otherwise an accepted rule could be lost.
                if (!PersistPendingMarfaSmartRule(parsed))
                {
                    _marfaPendingSmartRule = null;
                    output.Text += "\nНе удалось сохранить ожидающее правило. Подтверждение не открыто, сценарий не создан.";
                    MarfaCoreDiagnostics.Log("MARFA refused SMART_RULE confirmation because persistence failed.");
                    return;
                }
                _marfaPendingSmartRule = parsed;
                var confirmRule = new ContentDialog
                {
                    Title = "Сохранить сценарий Марфы?",
                    Content = parsed.Reply,
                    PrimaryButtonText = "Сохранить",
                    SecondaryButtonText = "Отмена"
                };
                if (!await ShowMarfaConfirmationAsync(confirmRule, output, true))
                {
                    // Suspension closes the transient dialog, but Android keeps
                    // the pending rule so the user can answer after service restart.
                    if (_isSuspended) return;
                    ClearPendingMarfaSmartRule();
                    output.Text += "\nСоздание сценария отменено.";
                    return;
                }
                if (_isSuspended) return;
                // Retain the pending record until durable scenario storage succeeds.
                // A restart can safely retry because each scenario has a stable ID.
                if (await SavePendingMarfaSmartRuleAsync(parsed, output))
                    ClearPendingMarfaSmartRule();
                else
                    output.Text += "\nОжидающее правило сохранено для повторной попытки.";
                return;
            }

            if (parsed.Action == LocalCommandAction.READ_VALUE)
            {
                // parsed.Reply already contains the sensor-aware spoken value.
                // Keep it as the final line so TTS reads the same normalized result.
                return;
            }
            if (parsed.Action != LocalCommandAction.CONTROL || parsed.ActionItems == null || parsed.ActionItems.Count == 0)
                return;

            // Match Android MarfaCommandExecutor: a single non-button control
            // already at the requested value is a no-op, not a fresh MQTT send.
            // BUTTON widgets are pulse/actions and must always be dispatched.
            if (parsed.ActionItems.Count == 1 &&
                (parsed.ScenarioPlan == null || parsed.ScenarioPlan.Prerequisites == null || parsed.ScenarioPlan.Prerequisites.Count == 0))
            {
                var onlyAction = parsed.ActionItems[0];
                var currentDevice = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == onlyAction.DeviceId);
                var currentWidget = currentDevice == null ? null : currentDevice.Widgets.FirstOrDefault(x => x.Id == onlyAction.WidgetId);
                if (currentWidget != null && !String.Equals(currentWidget.Type, "BUTTON", StringComparison.OrdinalIgnoreCase) &&
                    String.Equals(currentWidget.Value, onlyAction.Value, StringComparison.Ordinal))
                {
                    output.Text += "\nУже установлено: " + parsed.Reply.ToLowerInvariant();
                    return;
                }
            }

            var actionDescriptions = parsed.ActionItems.Select(action =>
            {
                var device = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == action.DeviceId);
                var widget = device == null ? null : device.Widgets.FirstOrDefault(x => x.Id == action.WidgetId);
                string deviceName = device == null ? action.DeviceId : (device.Name ?? action.DeviceId);
                string widgetName = widget == null ? action.WidgetId : (widget.Title ?? action.WidgetId);
                return "• " + deviceName + " / " + widgetName + " → " + action.Value;
            }).ToList();
            var confirmation = new ContentDialog
            {
                Title = "Подтвердить команду Марфы",
                Content = parsed.Reply + "\n\nПлан действий:\n" + String.Join("\n", actionDescriptions) +
                    (parsed.DelayMs > 0 ? "\n\nВыполнить через " + TimeSpan.FromMilliseconds(parsed.DelayMs).ToString() : "") +
                    ((parsed.ScenarioPlan != null && parsed.ScenarioPlan.Prerequisites != null && parsed.ScenarioPlan.Prerequisites.Count > 0)
                        ? "\n\nЗависимости сценария будут подготовлены до основной команды."
                        : ""),
                PrimaryButtonText = "Выполнить",
                SecondaryButtonText = "Отмена"
            };
            if (parsed.NeedsConfirmation)
            {
                bool confirmed = await ShowMarfaConfirmationAsync(confirmation, output, false, true);
                if (!confirmed)
                {
                    string refinement = _marfaVoiceConfirmationRefinement;
                    _marfaVoiceConfirmationRefinement = null;
                    if (!_isSuspended && !String.IsNullOrWhiteSpace(refinement))
                    {
                        output.Text += "\nПовторно разбираю уточнение: «" + refinement + "».";
                        await ExecuteNaturalMarfaCommandAsync(refinement, output);
                        // A non-command refinement must not leave the command that
                        // was just declined as the remembered target for a later
                        // pronoun ("закрой её"). CLARIFY/CONTROL/READ_VALUE retain
                        // their newly produced context.
                        if (_marfaLastNaturalAction == LocalCommandAction.NOT_FOUND)
                            _marfaCommandEngine.ClearDialogContext();
                        return;
                    }
                    _marfaCommandEngine.ClearDialogContext();
                    output.Text += "\nКоманда отменена.";
                    return;
                }
            }

            if (_isSuspended)
            {
                output.Text += "\nПриложение приостановлено. Команда не отправлена.";
                return;
            }

            var missingTarget = parsed.ActionItems.FirstOrDefault(action =>
            {
                var device = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == action.DeviceId);
                return device == null || !device.Widgets.Any(x => x.Id == action.WidgetId);
            });
            if (missingTarget != null)
            {
                output.Text += "\nНе найдено устройство или элемент " + missingTarget.WidgetId + ". Ничего не отправлено.";
                return;
            }

            if (parsed.DelayMs > 0)
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                // Keep all queue rows from this spoken multi-action command in
                // one cancellation group; the store still persists them atomically.
                string commandGroupId = Guid.NewGuid().ToString("N");
                var delayedItems = new List<DelayedDeviceCommand>();
                foreach (var action in parsed.ActionItems)
                {
                    var target = _dashboardSnapshot.Devices.First(x => x.Id == action.DeviceId);
                    var targetWidget = target.Widgets.First(x => x.Id == action.WidgetId);
                    bool isPrerequisite = parsed.ScenarioPlan != null &&
                        parsed.ScenarioPlan.Prerequisites.Any(x => x.DeviceId == action.DeviceId &&
                            x.WidgetId == action.WidgetId && x.Value == action.Value);
                    delayedItems.Add(new DelayedDeviceCommand
                    {
                        Id = Guid.NewGuid().ToString("N"),
                        DeviceId = action.DeviceId,
                        DeviceName = target.Name ?? "",
                        WidgetId = action.WidgetId,
                        WidgetName = targetWidget.Title ?? action.WidgetId,
                        Value = action.Value,
                        CreatedAtUnixMs = now,
                        CommandGroupId = commandGroupId,
                        ExecuteAtUnixMs = now + parsed.DelayMs + (isPrerequisite ? 0 : 3000),
                        ScenarioPrerequisitesJson = !isPrerequisite && parsed.ScenarioPlan != null &&
                            parsed.ScenarioPlan.Prerequisites != null && parsed.ScenarioPlan.Prerequisites.Count > 0
                            ? JsonConvert.SerializeObject(parsed.ScenarioPlan.Prerequisites)
                            : null,
                        ScenarioRequestedActionsJson = JsonConvert.SerializeObject(
                            parsed.ScenarioPlan == null ? parsed.ActionItems : requestedActions),
                        ScenarioPlannedActionsJson = JsonConvert.SerializeObject(
                            parsed.ScenarioPlan == null ? parsed.ActionItems : parsed.ScenarioPlan.Actions)
                    });
                }
                if (_delayedCommandStore.AddRange(delayedItems))
                    output.Text += "\nВ очередь поставлено: " + delayedItems.Count + " из " + parsed.ActionItems.Count +
                        ". Выполнение: " + DateTimeOffset.FromUnixTimeMilliseconds(now + parsed.DelayMs).ToLocalTime().ToString("g") + ".";
                else
                    output.Text += "\nНе удалось сохранить отложенную команду. Очередь не изменена.";
                return;
            }

            int sentCount = 0;
            int failedCount = 0;
            bool hasPrerequisites = parsed.ScenarioPlan != null &&
                parsed.ScenarioPlan.Prerequisites != null && parsed.ScenarioPlan.Prerequisites.Count > 0;
            bool dependencySequenceStopped = false;
            foreach (var action in parsed.ActionItems)
            {
                if (IsMarfaCommandSequenceCancelled(sequenceGeneration)) { dependencySequenceStopped = true; break; }
                var target = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == action.DeviceId);
                var targetWidget = target == null ? null : target.Widgets.FirstOrDefault(x => x.Id == action.WidgetId);
                if (target == null || targetWidget == null)
                {
                    output.Text += "\nУстройство или элемент исчезли из текущего состояния.";
                    failedCount++;
                    if (hasPrerequisites) { dependencySequenceStopped = true; break; }
                    continue;
                }
                if (!target.Online)
                {
                    output.Text += "\nУстройство «" + target.Name + "» сейчас не в сети.";
                    failedCount++;
                    if (hasPrerequisites) { dependencySequenceStopped = true; break; }
                    continue;
                }
                string commandId = await _mqtt.SendControlWithIdAsync(action.DeviceId, action.WidgetId, action.Value);
                if (String.IsNullOrWhiteSpace(commandId))
                {
                    output.Text += "\nMQTT не отправил команду для «" + (targetWidget.Title ?? action.WidgetId) + "».";
                    failedCount++;
                    if (hasPrerequisites) { dependencySequenceStopped = true; break; }
                    continue;
                }
                bool confirmedByDevice = await WaitForWidgetCommandConfirmationAsync(action.DeviceId, action.WidgetId, commandId, 5500, sequenceGeneration);
                if (!confirmedByDevice)
                {
                    output.Text += "\nESP32 не подтвердила команду «" + (targetWidget.Title ?? action.WidgetId) + "».";
                    failedCount++;
                    if (_isSuspended || IsMarfaCommandSequenceCancelled(sequenceGeneration) ||
                        IsWidgetCommandCancelled(action.DeviceId, action.WidgetId, commandId) || hasPrerequisites)
                    { dependencySequenceStopped = true; break; }
                    continue;
                }
                sentCount++;
                bool isPrerequisite = hasPrerequisites &&
                    parsed.ScenarioPlan.Prerequisites.Any(x => x.DeviceId == action.DeviceId &&
                        x.WidgetId == action.WidgetId && x.Value == action.Value);
                if (isPrerequisite)
                {
                    // Ticket-bound STATUS ACK is already the authoritative prerequisite confirmation.
                }
            }
            if (dependencySequenceStopped)
                output.Text += "\nПодготовительная последовательность остановлена. Подтверждено " +
                    sentCount + " из " + parsed.ActionItems.Count + " действий.";
            else if (failedCount > 0)
                output.Text += "\nПодтверждено " + sentCount + " из " + parsed.ActionItems.Count +
                    " независимых действий; не подтверждено: " + failedCount + ". Остальные действия проверены отдельно.";
            else
                output.Text += "\nПодтверждено ESP32: " + sentCount + " из " + parsed.ActionItems.Count + " действий.";
        }

        private async Task<bool> WaitForWidgetCommandConfirmationAsync(string deviceId, string widgetId, string commandId, int timeoutMs, int? marfaSequenceGeneration = null)
        {
            var deadline = DateTimeOffset.UtcNow.AddMilliseconds(timeoutMs);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (marfaSequenceGeneration.HasValue &&
                    IsMarfaCommandSequenceCancelled(marfaSequenceGeneration.Value)) return false;
                var device = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == deviceId);
                var widget = device == null ? null : device.Widgets.FirstOrDefault(x => x.Id == widgetId);
                if (widget == null || device == null || !device.Online) return false;
                // A later dashboard/scenario command can supersede this widget while
                // the voice route is awaiting telemetry. Never accept its ACK as ours.
                if (!String.Equals(widget.CommandId, commandId, StringComparison.Ordinal)) return false;
                string state = widget.CommandState ?? "";
                if (String.Equals(state, "CONFIRMED", StringComparison.OrdinalIgnoreCase)) return true;
                if (String.Equals(state, "TIMED_OUT", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(state, "SEND_FAILED", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(state, "CANCELLED", StringComparison.OrdinalIgnoreCase)) return false;
                if (_isSuspended) return false;
                await Task.Delay(200);
            }
            return false;
        }

        private bool IsMarfaCommandSequenceCancelled(int generation)
        {
            return _isSuspended || generation != System.Threading.Interlocked.CompareExchange(ref _marfaCommandSequenceGeneration, 0, 0);
        }

        private bool IsLifecycleSequenceCancelled(int generation)
        {
            return _isSuspended || generation != System.Threading.Interlocked.CompareExchange(ref _lifecycleGeneration, 0, 0);
        }
        private bool IsWidgetCommandCancelled(string deviceId, string widgetId, string commandId)
        {
            var device = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == deviceId);
            var widget = device == null ? null : device.Widgets.FirstOrDefault(x => x.Id == widgetId);
            return widget != null && String.Equals(widget.CommandId, commandId, StringComparison.Ordinal) &&
                String.Equals(widget.CommandState, "CANCELLED", StringComparison.OrdinalIgnoreCase);
        }
        private static string NormalizeControlValue(string value)
        {
            string text = (value ?? "").Trim().Replace(',', '.').ToLowerInvariant();
            if (new[] { "true", "on", "вкл", "включен", "включена", "включено", "работает", "открыт", "открыта" }.Contains(text)) return "1";
            if (new[] { "false", "off", "выкл", "выключен", "выключена", "выключено", "закрыт", "закрыта" }.Contains(text)) return "0";
            return text;
        }

        private static bool ValuesEquivalent(string left, string right)
        {
            double a, b;
            string x = NormalizeControlValue(left);
            string y = NormalizeControlValue(right);
            if (Double.TryParse(x, NumberStyles.Any, CultureInfo.InvariantCulture, out a) &&
                Double.TryParse(y, NumberStyles.Any, CultureInfo.InvariantCulture, out b))
                return Math.Abs(a - b) < 0.000001;
            return String.Equals(x, y, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsMarfaStopPhrase(string phrase)
        {
            string normalized = NormalizeVoicePhrase(phrase);
            string[] words = normalized.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int wakeIndex = Array.FindIndex(words, word => word == "марфа" || word == "марфу" ||
                word == "марфе" || word == "марфой" || word == "марфы" || word == "марф");
            string command = String.Join(" ", (wakeIndex >= 0 ? words.Skip(wakeIndex + 1) : words)
                .Where(word => word != "пожалуйста" && word != "прошу"));
            return command == "стоп" || command == "остановись" || command == "отмена" || command == "отменить";
        }
        private bool TryHandleMarfaStop(string phrase, TextBlock output)
        {
            string normalized = NormalizeVoicePhrase(phrase);
            string[] words = normalized.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
            int wakeIndex = Array.FindIndex(words, word =>
                word == "марфа" || word == "марфу" || word == "марфе" ||
                word == "марфой" || word == "марфы" || word == "марф");
            IEnumerable<string> commandWords = wakeIndex >= 0 ? words.Skip(wakeIndex + 1) : words;
            string command = String.Join(" ", commandWords.Where(word =>
                word != "пожалуйста" && word != "прошу"));
            if (command != "стоп" && command != "остановись" &&
                command != "отмена" && command != "отменить")
                return false;

            System.Threading.Interlocked.Increment(ref _marfaCommandSequenceGeneration);
            // Match Android tts.stop(): invalidate queued/in-progress Marfa speech
            // and terminate active playback before announcing the cancellation.
            System.Threading.Interlocked.Increment(ref _marfaSpeechGeneration);
            try { _marfaAudio?.Stop(); } catch { }
            CompleteMarfaSpeechPlayback(false);
            _marfaWakeUntil = DateTimeOffset.MinValue;
            System.Threading.Interlocked.Exchange(ref _marfaWakeCaptureStarted, 0);
            _marfaFollowUpPending = false;
            ClearPendingMarfaSmartRule();
            _marfaCommandEngine.ClearDialogContext();
            _marfaAwaitingVoiceConfirmation = false;
            _marfaVoiceConfirmation = false;
            _marfaActiveDialog?.Hide();

            // Stop is scoped to Marfa's dialogue and its not-yet-started scheduled
            // command. It must not cancel manual panel controls or automation work.
            // A delayed group already claimed for dispatch is left running, matching
            // Android cancelLatestScheduled(): an already-started task cannot be cancelled.

            // Android chooses the newest scheduled item first and attempts one
            // atomic cancellation. If that newest item has already started, it
            // does not fall back and cancel an older queued command.
            IList<DelayedDeviceCommand> queuedCommands;
            try
            {
                queuedCommands = _delayedCommandStore.GetAll();
            }
            catch (Exception ex)
            {
                output.Text = "Не удалось прочитать очередь отложенных команд; отмена не выполнена.";
                MarfaCoreDiagnostics.Log("MARFA stop: delayed command queue read failed: " + ex.Message);
                return true;
            }
            var latest = queuedCommands.OrderByDescending(item => item.ExecuteAtUnixMs).FirstOrDefault();
            if (latest != null)
            {
                var commandGroup = String.IsNullOrWhiteSpace(latest.CommandGroupId)
                    ? new List<DelayedDeviceCommand> { latest }
                    : queuedCommands.Where(item => String.Equals(
                        item.CommandGroupId, latest.CommandGroupId, StringComparison.Ordinal)).ToList();
                var inFlight = commandGroup.FirstOrDefault(item => _delayedCommandsInFlight.Contains(item.Id));
                if (inFlight != null)
                {
                    output.Text = "Последняя команда (или её часть) уже отправляется устройству и не может быть отменена целиком.";
                    MarfaCoreDiagnostics.Log("MARFA stop: latest delayed command group is in flight group=" +
                        (latest.CommandGroupId ?? latest.Id) + " item=" + inFlight.Id);
                }
                else if (_delayedCommandStore.RemoveGroup(latest.CommandGroupId, latest.Id))
                {
                    output.Text = commandGroup.Count > 1
                        ? "Отменила оставшиеся части составной запланированной команды (" + commandGroup.Count + ")."
                        : "Отменила последнюю запланированную команду.";
                    MarfaCoreDiagnostics.Log("MARFA stop: cancelled latest delayed command group=" +
                        (latest.CommandGroupId ?? latest.Id) + " items=" + commandGroup.Count);
                }
                else
                {
                    output.Text = "Не удалось сохранить отмену команды. Очередь не изменена.";
                    MarfaCoreDiagnostics.Log("MARFA stop: delayed command group cancellation persistence failed " +
                        (latest.CommandGroupId ?? latest.Id));
                }
            }
            else
            {
                output.Text = "Диалог Марфы остановлен.";
                MarfaCoreDiagnostics.Log("MARFA stop: no delayed command; dialogue context cleared");
            }
            return true;
        }

        // Android MarfaIntelligence acknowledges context-rich utterances before
        // semantic resolution. Keep that conversational feedback on UWP while
        // using the platform speech synthesizer instead of Android TTS.
        private static bool IsLikelyContextualMarfaCommand(string command)
        {
            string normalized = EmojiSemanticText.Normalize(command ?? "")
                .ToLowerInvariant().Replace('ё', 'е');
            normalized = System.Text.RegularExpressions.Regex.Replace(
                normalized, @"[^a-zа-я0-9:,.]+", " ");
            normalized = System.Text.RegularExpressions.Regex.Replace(normalized, @"\s+", " ")
                .Trim();
            normalized = System.Text.RegularExpressions.Regex.Replace(
                normalized, @"\b(?:пожалуйста|прошу|марф|марфа|марфу|марфе|марфой)\b", " ");
            normalized = System.Text.RegularExpressions.Regex.Replace(normalized, @"\s+", " ")
                .Trim();
            if (normalized.Length == 0) return false;
            string padded = " " + normalized + " ";
            return new[] { " там ", " здесь ", " где ", " у ", " около ", " возле ",
                " рядом ", " для ", " внутри ", " снаружи ", " в ", " на " }
                .Any(token => padded.Contains(token)) || normalized.Split(' ').Length >= 5;
        }

        private static string MarfaContextAcknowledgement(string command)
        {
            string normalized = EmojiSemanticText.Normalize(command ?? "")
                .ToLowerInvariant().Replace('ё', 'е');
            return normalized.Contains("где ") || normalized.Contains(" там") ||
                normalized.Contains("у ") || normalized.Contains("для ")
                ? "Поняла. Уточняю, какой объект вы имеете в виду."
                : "Поняла. Уточняю команду.";
        }

        private static string NormalizeVoicePhrase(string value)
        {
            if (String.IsNullOrWhiteSpace(value)) return "";
            var chars = value.Trim().ToLowerInvariant().Replace('ё', 'е').Select(ch =>
                Char.IsLetterOrDigit(ch) || Char.IsWhiteSpace(ch) ? ch : ' ').ToArray();
            return String.Join(" ", new string(chars).Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries));
        }

        private sealed class TrainedCommandRepositoryAdapter : ITrainedCommandRepository
        {
            private readonly TrainedVoiceCommandStore _store;
            public TrainedCommandRepositoryAdapter(TrainedVoiceCommandStore store) { _store = store; }
            public IList<ESP32AIControl.UWP.Core.Marfa.TrainedVoiceCommand> Load()
            {
                return _store.Load().Select(x => new ESP32AIControl.UWP.Core.Marfa.TrainedVoiceCommand
                {
                    Phrase = x.Phrase, DeviceId = x.DeviceId, WidgetId = x.WidgetId, Value = x.Value,
                    Variants = (x.Variants ?? new List<string>()).ToList()
                }).ToList();
            }
        }

        private async Task ExecuteTrainedVoiceCommandAsync(string recognizedText, TextBlock output)
        {
            int sequenceGeneration = System.Threading.Interlocked.CompareExchange(ref _marfaCommandSequenceGeneration, 0, 0);
            var matcher = new TrainedCommandMatcher(new TrainedCommandRepositoryAdapter(_trainedCommandStore));
            var matches = matcher.MatchAll(recognizedText);
            if (matches.Count == 0)
            {
                await ExecuteNaturalMarfaCommandAsync(recognizedText, output);
                return;
            }

            var resolved = new List<Tuple<ESP32AIControl.UWP.Core.Marfa.TrainedVoiceCommand, DeviceModel, WidgetModel>>();
            int skipped = 0;
            foreach (var match in matches)
            {
                var device = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == match.DeviceId);
                var widget = device == null ? null : device.Widgets.FirstOrDefault(x => x.Id == match.WidgetId);
                if (device == null || widget == null)
                {
                    skipped++;
                    MarfaCoreDiagnostics.Log("Trained command target is missing: " + match.DeviceId + "/" + match.WidgetId);
                    continue;
                }
                resolved.Add(Tuple.Create(match, device, widget));
            }

            var spokenValues = new List<string>();
            foreach (var item in resolved.Where(x => x.Item1.Value == TrainedCommandConstants.ReadValue))
            {
                var widget = item.Item3;
                string widgetType = (widget.Type ?? "").Trim();
                if (!String.Equals(widgetType, "VALUE", StringComparison.OrdinalIgnoreCase) &&
                    !String.Equals(widgetType, "STATUS", StringComparison.OrdinalIgnoreCase))
                {
                    skipped++;
                    continue;
                }
                string title = String.IsNullOrWhiteSpace(widget.Title) ? item.Item1.WidgetId : widget.Title;
                string rawValue = (widget.Value ?? "").Trim();
                spokenValues.Add(String.IsNullOrWhiteSpace(rawValue) || rawValue == "—"
                    ? title + ": значение пока неизвестно"
                    : title + ": " + MarfaSpeechTextFormatter.FormatTemperatureForSpeech(rawValue, widget.Unit, title));
            }

            var controlTargets = resolved.Where(x => x.Item1.Value != TrainedCommandConstants.ReadValue).ToList();
            controlTargets = controlTargets.Where(x =>
            {
                string widgetType = (x.Item3.Type ?? "").Trim().ToUpperInvariant();
                bool supported = widgetType == "TOGGLE" || widgetType == "BUTTON" || widgetType == "INPUT";
                if (!supported) skipped++;
                return supported;
            }).ToList();

            if (controlTargets.Count == 0)
            {
                if (spokenValues.Count > 0) output.Text += "\n" + String.Join(". ", spokenValues);
                else output.Text += "\nСохранённая команда найдена, но подходящих действий нет.";
                if (skipped > 0) output.Text += " Пропущено действий: " + skipped + ".";
                return;
            }

            var trainedActions = controlTargets.Select(x => new LocalCommandActionItem {
                DeviceId = x.Item1.DeviceId, WidgetId = x.Item1.WidgetId, Value = x.Item1.Value
            }).ToList();
            var scenarioPlan = IoTScenarioCommandPlanner.Plan(trainedActions, BuildMarfaDeviceSnapshot(), _marfaScenarioStore.GetAll());
            if (!String.IsNullOrWhiteSpace(scenarioPlan.BlockedReason))
            {
                output.Text += "\nОбученная команда остановлена сценарием: " + scenarioPlan.BlockedReason;
                if (spokenValues.Count > 0) output.Text += "\n" + String.Join(". ", spokenValues);
                if (skipped > 0) output.Text += "\nПропущено действий: " + skipped + ".";
                return;
            }
            var planDescriptions = scenarioPlan.Actions.Select(action =>
            {
                var device = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == action.DeviceId);
                var widget = device == null ? null : device.Widgets.FirstOrDefault(x => x.Id == action.WidgetId);
                return "• " + (device == null ? action.DeviceId : device.Name) + " / " +
                    (widget == null ? action.WidgetId : widget.Title) + " → " + action.Value;
            }).ToList();
            if (scenarioPlan.Actions.Count > 1 || scenarioPlan.Prerequisites.Count > 0)
            {
                var confirm = new ContentDialog
                {
                    Title = "Подтвердить обученную команду",
                    Content = "Марфа выполнит:\n" + String.Join("\n", planDescriptions) +
                        (scenarioPlan.Prerequisites.Count > 0
                            ? "\n\nПеред основной командой будут подготовлены зависимости сценария:\n" +
                                String.Join("\n", scenarioPlan.Prerequisites.Select(x => "• " + x.Reason))
                            : ""),
                    PrimaryButtonText = "Выполнить",
                    SecondaryButtonText = "Отмена"
                };
                if (!await ShowMarfaConfirmationAsync(confirm, output))
                {
                    output.Text += "\nОбученная команда отменена.";
                    return;
                }
                if (_isSuspended)
                {
                    output.Text += "\nПриложение приостановлено. Обученная команда не отправлена.";
                    return;
                }
            }

            int sent = 0;
            int failedCount = 0;
            bool hasPrerequisites = scenarioPlan.Prerequisites != null && scenarioPlan.Prerequisites.Count > 0;
            bool dependencySequenceStopped = false;
            foreach (var action in scenarioPlan.Actions)
            {
                if (IsMarfaCommandSequenceCancelled(sequenceGeneration)) { dependencySequenceStopped = true; break; }
                var targetDevice = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == action.DeviceId);
                var targetWidget = targetDevice == null ? null : targetDevice.Widgets.FirstOrDefault(x => x.Id == action.WidgetId);
                if (targetDevice == null || targetWidget == null || !targetDevice.Online)
                {
                    output.Text += "\nУстройство или элемент «" + action.WidgetId + "» недоступен.";
                    failedCount++;
                    if (hasPrerequisites) { dependencySequenceStopped = true; break; }
                    continue;
                }
                string commandId = await _mqtt.SendControlWithIdAsync(action.DeviceId, action.WidgetId, action.Value);
                if (String.IsNullOrWhiteSpace(commandId))
                {
                    output.Text += "\nНе удалось отправить действие «" + (targetWidget.Title ?? action.WidgetId) + "».";
                    failedCount++;
                    if (hasPrerequisites) { dependencySequenceStopped = true; break; }
                    continue;
                }
                if (!await WaitForWidgetCommandConfirmationAsync(action.DeviceId, action.WidgetId, commandId, 5500, sequenceGeneration))
                {
                    output.Text += "\nESP32 не подтвердила действие «" + (targetWidget.Title ?? action.WidgetId) + "».";
                    failedCount++;
                    if (_isSuspended || IsMarfaCommandSequenceCancelled(sequenceGeneration) ||
                        IsWidgetCommandCancelled(action.DeviceId, action.WidgetId, commandId) || hasPrerequisites)
                    { dependencySequenceStopped = true; break; }
                    continue;
                }
                sent++;
                // The ticket-bound STATUS ACK already validates the ESP32-transformed
                // value (round/multiply/plus/map). Comparing raw action.Value here
                // would reject a valid prerequisite when the widget transforms input.
            }
            output.Text += dependencySequenceStopped
                ? "\nПодготовительная последовательность остановлена. Подтверждено " + sent + " из " + scenarioPlan.Actions.Count + " действий."
                : "\nПодтверждено обученных действий: " + sent + " из " + scenarioPlan.Actions.Count +
                    (failedCount > 0 ? "; не подтверждено: " + failedCount + "." : ".");
            if (spokenValues.Count > 0) output.Text += "\n" + String.Join(". ", spokenValues);
            if (skipped > 0) output.Text += "\nПропущено действий: " + skipped + ".";
        }

        private readonly TrainedVoiceCommandStore _trainedCommandStore = new TrainedVoiceCommandStore();

        private async void ShowTrainCommandDialog(DeviceModel device, WidgetModel widget)
        {
            if (device == null || widget == null) return;
            string type = (widget.Type ?? "").Trim().ToUpperInvariant();
            if (type != "TOGGLE" && type != "BUTTON" && type != "INPUT" && type != "VALUE" && type != "STATUS")
            {
                StatusText.Text = "Этот тип виджета нельзя обучить голосовой команде.";
                return;
            }

            var existingPhrases = _trainedCommandStore.Load()
                .Select(x => (x.Phrase ?? "").Trim())
                .Where(x => x.Length > 0)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase).ToList();

            var phrase = new TextBox {
                PlaceholderText = "Фраза, например: открой форточку",
                AcceptsReturn = false,
                TextWrapping = TextWrapping.NoWrap,
                MinHeight = 48,
                FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility),
                Padding = new Thickness(12, 8, 12, 8),
                Tag = "AndroidSp:16"
            };
            var attachExisting = new CheckBox {
                Content = "Добавить действие к существующей команде",
                IsEnabled = existingPhrases.Count > 0,
                Margin = new Thickness(0, 8, 0, 4)
            };
            var existing = new ComboBox {
                ItemsSource = existingPhrases,
                Visibility = Visibility.Collapsed,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinWidth = 240
            };
            if (existingPhrases.Count > 0) existing.SelectedIndex = 0;
            var voice = AndroidOutlinedButton("🎤 Произнести фразу");
            voice.Margin = new Thickness(0, 4, 0, 8);
            voice.Click += async (s, e) =>
            {
                voice.IsEnabled = false;
                try
                {
                    string spoken = await RecognizeMarfaOnceAsync();
                    if (!String.IsNullOrWhiteSpace(spoken)) phrase.Text = spoken.Trim();
                    else StatusText.Text = "Фраза не распознана.";
                }
                catch (Exception ex) { StatusText.Text = "Ошибка голосового ввода: " + ex.Message; }
                finally { voice.IsEnabled = true; }
            };
            attachExisting.Checked += (s, e) =>
            {
                phrase.Visibility = Visibility.Collapsed;
                voice.Visibility = Visibility.Collapsed;
                existing.Visibility = Visibility.Visible;
            };
            attachExisting.Unchecked += (s, e) =>
            {
                phrase.Visibility = Visibility.Visible;
                voice.Visibility = Visibility.Visible;
                existing.Visibility = Visibility.Collapsed;
            };

            var actionOptions = type == "VALUE" || type == "STATUS"
                ? new List<string> { "Произнести текущее значение" }
                : type == "INPUT"
                    ? new List<string> { "Отправить значение в поле" }
                    : new List<string> { "Включить / открыть", "Выключить / закрыть" };
            var action = new ComboBox {
                ItemsSource = actionOptions, SelectedIndex = 0,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                MinWidth = 240, Margin = new Thickness(0, 4, 0, 8)
            };
            var inputValue = new TextBox {
                PlaceholderText = "Значение для поля ввода",
                AcceptsReturn = false,
                TextWrapping = TextWrapping.NoWrap,
                MinHeight = 48,
                FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility),
                Padding = new Thickness(12, 8, 12, 8),
                Tag = "AndroidSp:16",
                Visibility = type == "INPUT" ? Visibility.Visible : Visibility.Collapsed
            };
            var form = new StackPanel();
            form.Children.Add(new TextBlock { Text = "Виджет: " + widget.Title, TextWrapping = TextWrapping.Wrap, FontWeight = Windows.UI.Text.FontWeights.SemiBold });
            form.Children.Add(phrase);
            form.Children.Add(voice);
            form.Children.Add(attachExisting);
            form.Children.Add(existing);
            form.Children.Add(new TextBlock { Text = "Действие для этого виджета" });
            form.Children.Add(action);
            form.Children.Add(inputValue);

            var dialogContent = new StackPanel();
            dialogContent.Children.Add(new TextBlock {
                Text = "Новую фразу можно создать отдельно или добавить действие к уже сохранённой. Несколько виджетов с одинаковой фразой будут выполняться вместе.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility),
                Tag = "AndroidSp:14",
                Margin = new Thickness(20, 0, 20, 4)
            });
            dialogContent.Children.Add(new Border {
                Padding = new Thickness(20, 8, 20, 4),
                Child = form
            });

            var dialog = new ContentDialog {
                Title = "Обучить Марфу",
                Content = new ScrollViewer { Content = dialogContent, MaxHeight = 520 },
                PrimaryButtonText = "Сохранить",
                SecondaryButtonText = "Отмена"};
            var result = await ShowAndroidDialogAsync(dialog);
            if (result != ContentDialogResult.Primary) return;

            bool attach = attachExisting.IsChecked == true;
            string cleanPhrase = attach
                ? Convert.ToString(existing.SelectedItem ?? "").Trim()
                : (phrase.Text ?? "").Trim();
            if (cleanPhrase.Length == 0 || (attach && existingPhrases.Count == 0))
            {
                StatusText.Text = attach ? "Сначала создайте обученную команду." : "Введите или произнесите фразу.";
                return;
            }
            string value;
            if (type == "VALUE" || type == "STATUS") value = ESP32AIControl.UWP.Core.Marfa.TrainedCommandConstants.ReadValue;
            else if (type == "INPUT") value = (inputValue.Text ?? "").Trim();
            else value = action.SelectedIndex == 0 ? "1" : "0";
            if (String.IsNullOrWhiteSpace(value))
            {
                StatusText.Text = "Введите значение, которое нужно отправлять в поле.";
                return;
            }

            _trainedCommandStore.Add(new TrainedVoiceCommand {
                Phrase = cleanPhrase,
                DeviceId = device.Id,
                WidgetId = widget.Id,
                Value = value,
                Variants = new List<string> { cleanPhrase }
            });
            bool persisted = _trainedCommandStore.Load().Any(x =>
                String.Equals(x.Phrase, cleanPhrase, StringComparison.OrdinalIgnoreCase) &&
                x.DeviceId == device.Id && x.WidgetId == widget.Id && x.Value == value);
            if (!persisted)
            {
                StatusText.Text = "Не удалось сохранить обучение: хранилище достигло ограничения размера.";
                return;
            }
            StatusText.Text = (attach ? "Действие добавлено к команде: " : "Команда обучена: ") + cleanPhrase;
            if (PageTitle.Text == "Команды") ShowCommands();
        }

        private void Commands_Click(object sender, RoutedEventArgs e)
        {
            ShowCommands();
            UpdateNavigation(CommandsNav);
        }

        private void ShowCommands()
        {
            SetSection("Команды", "Обученные команды", "Сохранённые фразы, варианты произношения и действия для устройств ESP32.");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();

            var root = new StackPanel { Margin = new Thickness(0) };
            var commands = _trainedCommandStore.Load();
            if (commands.Count == 0)
            {
                root.VerticalAlignment = VerticalAlignment.Center;
                root.Margin = new Thickness(20, 40, 20, 40);
                root.Children.Add(new TextBlock {
                    Text = "Пока нет обученных команд.\n\nЗажмите переключатель виджета на главном экране и запишите фразу.",
                    FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16", TextWrapping = TextWrapping.Wrap,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    TextAlignment = TextAlignment.Center,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 176, 176, 176))
                });
            }
            else
            {
                var header = new Grid { Margin = new Thickness(0, 0, 0, 8) };
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var count = new TextBlock {
                    Text = "Записанные команды: " + commands.Count,
                    FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(count, 0);
                header.Children.Add(count);
                var clear = AndroidOutlinedButton("Очистить всё");
                clear.Click += async (sender, args) =>
                {
                    var confirm = new ContentDialog {
                        Title = "Очистить обученные команды?",
                        Content = "Будут удалены все сохранённые фразы и их варианты. Настройки MQTT и другие данные приложения не изменятся.",
                        PrimaryButtonText = "Удалить всё",
                        SecondaryButtonText = "Отмена"
                    };
                    if (await ShowAndroidDialogAsync(confirm) == ContentDialogResult.Primary)
                    {
                        _trainedCommandStore.Clear();
                        ShowCommands();
                    }
                };
                Grid.SetColumn(clear, 1);
                header.Children.Add(clear);
                root.Children.Add(header);

                foreach (var command in commands)
                {
                    var device = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == command.DeviceId);
                    var widget = device == null ? null : device.Widgets.FirstOrDefault(x => x.Id == command.WidgetId);
                    string deviceName = device == null || String.IsNullOrWhiteSpace(device.Name) ? command.DeviceId : device.Name;
                    string widgetName = widget == null || String.IsNullOrWhiteSpace(widget.Title) ? command.WidgetId : widget.Title;
                    string action = command.Value == "__READ_VALUE__" ? "ПРОИЗНЕСТИ ЗНАЧЕНИЕ" :
                        command.Value == "1" ? "ВКЛ / ОТКРЫТЬ" :
                        command.Value == "0" ? "ВЫКЛ / ЗАКРЫТЬ" : "ОТПРАВИТЬ ЗНАЧЕНИЕ: " + command.Value;

                    var content = new Grid();
                    content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var details = new StackPanel();
                    Grid.SetColumn(details, 0);
                    content.Children.Add(details);
                    details.Children.Add(new TextBlock {
                        Text = "«" + command.Phrase + "»",
                        FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                        TextWrapping = TextWrapping.Wrap
                    });
                    details.Children.Add(new TextBlock {
                        Text = deviceName + "  •  " + widgetName,
                        FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", TextWrapping = TextWrapping.Wrap,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 185, 185, 193)),
                        Margin = new Thickness(0, 5, 0, 0)
                    });
                    details.Children.Add(new TextBlock {
                        Text = action, FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                        FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 208, 188, 255)),
                        Margin = new Thickness(0, 0, 0, 0)
                    });

                    var addVariant = AndroidOutlinedButton("➕ Добавить вариант фразы");
                    addVariant.Click += async (sender, args) =>
                    {
                        var input = new TextBox {
                            PlaceholderText = "Другой вариант этой фразы",
                            MinWidth = 240,
                            MinHeight = 48,
                            FontSize = 17,
                            Padding = new Thickness(12, 4, 12, 4),
                            Tag = "AndroidCustomPadding",
                            Margin = new Thickness(0, 8, 0, 4)
                        };
                        var speak = AndroidOutlinedButton("🎤 Произнести вариант");
                        speak.HorizontalAlignment = HorizontalAlignment.Stretch;
                        speak.Margin = new Thickness(0, 4, 0, 0);
                        var dialogContent = new StackPanel {
                            Margin = new Thickness(20, 8,
                                20, 4)
                        };
                        dialogContent.Children.Add(new TextBlock {
                            Text = "Команда: «" + command.Phrase + "»",
                            FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                            TextWrapping = TextWrapping.Wrap
                        });
                        dialogContent.Children.Add(new TextBlock {
                            Text = "Произнесите или введите другой вариант этой команды.",
                            TextWrapping = TextWrapping.Wrap,
                            FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)),
                            Margin = new Thickness(0, 6, 0, 0)
                        });
                        dialogContent.Children.Add(input);
                        dialogContent.Children.Add(speak);
                        var dialog = new ContentDialog {
                            Title = "Добавить вариант",
                            Content = dialogContent,
                            PrimaryButtonText = "Сохранить",
                            SecondaryButtonText = "Отмена"
                        };
                        speak.Click += async (s, a) =>
                        {
                            speak.IsEnabled = false;
                            try
                            {
                                var spoken = await RecognizeMarfaOnceAsync();
                                if (!String.IsNullOrWhiteSpace(spoken)) input.Text = spoken.Trim();
                                else StatusText.Text = "Вариант не распознан.";
                            }
                            catch (Exception ex) { StatusText.Text = "Ошибка распознавания варианта: " + ex.Message; }
                            finally { speak.IsEnabled = true; }
                        };
                        dialog.PrimaryButtonClick += (s, a) =>
                        {
                            string value = (input.Text ?? "").Trim();
                            if (value.Length == 0)
                            {
                                a.Cancel = true;
                                StatusText.Text = "Введите или произнесите новый вариант фразы.";
                                return;
                            }
                            _trainedCommandStore.AddVariant(command.Phrase, value);
                            ShowCommands();
                            StatusText.Text = "Вариант добавлен к команде: " + command.Phrase;
                        };
                        await ShowAndroidDialogAsync(dialog);
                    };
                    addVariant.HorizontalAlignment = HorizontalAlignment.Left;
                    addVariant.Margin = new Thickness(0, 8, 0, 0);
                    details.Children.Add(addVariant);

                    var remove = AndroidTextButton("🗑");
                    remove.Margin = new Thickness(8, 0, 0, 0);
                    remove.VerticalAlignment = VerticalAlignment.Center;
                    remove.Click += async (sender, args) =>
                    {
                        var confirm = new ContentDialog {
                            Content = "Удалить фразу «" + command.Phrase + "» для этого виджета?",
                            PrimaryButtonText = "Удалить",
                            SecondaryButtonText = "Отмена"
                        };
                        if (await ShowAndroidDialogAsync(confirm) == ContentDialogResult.Primary)
                        {
                            _trainedCommandStore.Remove(command);
                            ShowCommands();
                        }
                    };
                    Grid.SetColumn(remove, 1);
                    content.Children.Add(remove);

                    root.Children.Add(new Border {
                        Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43)),
                        BorderThickness = new Thickness(0),
                        CornerRadius = new CornerRadius(12),
                        Padding = new Thickness(14, 14, 8, 14),
                        Margin = new Thickness(0, 0, 0, 8),
                        Child = content
                    });
                }
            }

            DashboardHost.Children.Add(root);
            ApplyTextScaleToTree(root);
        }

        private void RenderTrainedCommands(StackPanel root)
        {
            // The trained-commands page is rendered as a read/manage list by ShowCommands().
            // Keep this method as a compatibility entry point for older callers.
            ShowCommands();
        }

        private void History_Click(object sender, RoutedEventArgs e)
        {
            ShowHistory();
            UpdateNavigation(HistoryNav);
        }

        private List<HistoryCompositeGraph> LoadHistoryCompositeGraphs()
        {
            const string key = "history_composite_graphs";
            try
            {
                object raw;
                if (!ApplicationData.Current.LocalSettings.Values.TryGetValue(key, out raw))
                    return new List<HistoryCompositeGraph>();
                var graphs = JsonConvert.DeserializeObject<List<HistoryCompositeGraph>>(Convert.ToString(raw));
                return graphs == null ? new List<HistoryCompositeGraph>() : graphs
                    .Where(x => x != null && x.Members != null && x.Members.Count > 0)
                    .Select(x => {
                        x.Members = x.Members.Where(m => m != null &&
                            !String.IsNullOrWhiteSpace(m.DeviceId) &&
                            !String.IsNullOrWhiteSpace(m.WidgetId)).Take(3).ToList();
                        if (String.IsNullOrWhiteSpace(x.Id)) x.Id = Guid.NewGuid().ToString("N");
                        if (String.IsNullOrWhiteSpace(x.Title)) x.Title = "График";
                        return x;
                    }).Where(x => x.Members.Count > 0).ToList();
            }
            catch { return new List<HistoryCompositeGraph>(); }
        }

        private void SaveHistoryCompositeGraphs(List<HistoryCompositeGraph> graphs)
        {
            string json = JsonConvert.SerializeObject(graphs ?? new List<HistoryCompositeGraph>());
            if (json.Length <= 6000)
                ApplicationData.Current.LocalSettings.Values["history_composite_graphs"] = json;
            else
                MarfaCoreDiagnostics.Log("Composite history graph settings exceed LocalSettings limit; previous settings preserved.");
        }

        private static bool IsHistoryWidgetTimerOrChart(WidgetModel widget)
        {
            if (widget == null) return true;
            var config = widget.ReadConfig();
            object raw;
            string subtype = config.TryGetValue("subtype", out raw) ? Convert.ToString(raw) : "";
            string configuredWidget = config.TryGetValue("widget", out raw) ? Convert.ToString(raw) : "";
            return String.Equals(subtype, "Timer", StringComparison.OrdinalIgnoreCase) ||
                (widget.EffectiveDefinition ?? "").StartsWith("chart", StringComparison.OrdinalIgnoreCase) ||
                String.Equals(configuredWidget, "chart", StringComparison.OrdinalIgnoreCase);
        }

        private static bool TryParseHistoryWidgetValue(WidgetModel widget, out double number)
        {
            number = 0;
            if (widget == null || IsHistoryWidgetTimerOrChart(widget)) return false;
            string raw = (widget.Value ?? "").Trim();
            string type = (widget.Type ?? "").Trim().ToUpperInvariant();
            if (type == "VALUE" || type == "INPUT")
            {
                return Double.TryParse(raw.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out number) &&
                    !Double.IsNaN(number) && !Double.IsInfinity(number);
            }
            if (type == "TOGGLE" || type == "BUTTON")
            {
                switch (raw.ToLowerInvariant())
                {
                    case "1": case "on": case "true": case "yes": case "вкл": case "включено": number = 1; return true;
                    case "0": case "off": case "false": case "no": case "выкл": case "выключено": number = 0; return true;
                }
                double binary;
                if (Double.TryParse(raw.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out binary) &&
                    (binary == 0.0 || binary == 1.0))
                {
                    number = binary;
                    return true;
                }
            }
            return false;
        }

        private static bool IsHistorySensorWidget(WidgetModel widget)
        {
            double number;
            return widget != null && String.Equals(widget.Type, "VALUE", StringComparison.OrdinalIgnoreCase) &&
                TryParseHistoryWidgetValue(widget, out number);
        }

        private static bool IsHistoryGraphWidget(WidgetModel widget)
        {
            double number;
            return TryParseHistoryWidgetValue(widget, out number);
        }

        private List<Tuple<DeviceModel, WidgetModel>> GetHistoryWidgetChoices()
        {
            return _dashboardSnapshot.Devices
                .SelectMany(device => device.Widgets.Where(IsHistoryGraphWidget)
                    .Select(widget => Tuple.Create(device, widget)))
                .OrderBy(x => x.Item1.Name).ThenBy(x => x.Item2.Title).ToList();
        }

        private List<Tuple<DeviceModel, WidgetModel>> GetHistorySensorChoices()
        {
            return _dashboardSnapshot.Devices
                .SelectMany(device => device.Widgets.Where(IsHistorySensorWidget)
                    .Select(widget => Tuple.Create(device, widget)))
                .OrderBy(x => x.Item2.Page).ThenBy(x => x.Item2.Order).ThenBy(x => x.Item2.Title).ToList();
        }

        private string BuildHistoryInventoryFingerprint()
        {
            return String.Join("|", _dashboardSnapshot.Devices
                .OrderBy(device => device.Id)
                .SelectMany(device => device.Widgets.OrderBy(widget => widget.Id)
                    .Select(widget => device.Id + "/" + widget.Id + ":" +
                        (IsHistorySensorWidget(widget) ? "S" : "-") +
                        (IsHistoryGraphWidget(widget) ? "G" : "-"))));
        }

        private List<HistoryCompositeGraph> MigrateHistorySensorGraphs(List<HistoryCompositeGraph> graphs)
        {
            if (_dashboardSnapshot.Devices.Count == 0) return graphs;
            const string key = "history_migrated_sensor_keys";
            var processed = new HashSet<string>(StringComparer.Ordinal);
            try
            {
                object raw;
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue(key, out raw))
                {
                    var saved = JsonConvert.DeserializeObject<List<string>>(Convert.ToString(raw));
                    if (saved != null) processed.UnionWith(saved);
                }
            }
            catch { }
            bool changed = false;
            foreach (var device in _dashboardSnapshot.Devices)
            {
                foreach (var widget in device.Widgets.Where(IsHistorySensorWidget))
                {
                    string sensorKey = device.Id + "\u001f" + widget.Id;
                    if (!processed.Add(sensorKey)) continue;
                    bool alreadyIncluded = graphs.Any(graph => graph.Members.Any(member =>
                        member.DeviceId == device.Id && member.WidgetId == widget.Id));
                    if (!alreadyIncluded)
                    {
                        graphs.Add(new HistoryCompositeGraph {
                            Id = "sensor-" + device.Id.Length + ":" + device.Id + ":" + widget.Id,
                            Title = String.IsNullOrWhiteSpace(widget.Title) ? widget.Id : widget.Title,
                            Members = new List<HistoryCompositeMember> {
                                new HistoryCompositeMember { DeviceId = device.Id, WidgetId = widget.Id, YAxisGroup = 0 }
                            }
                        });
                        changed = true;
                    }
                }
            }
            try
            {
                string json = JsonConvert.SerializeObject(processed.ToList());
                if (json.Length <= 6000) ApplicationData.Current.LocalSettings.Values[key] = json;
            }
            catch { }
            if (changed) SaveHistoryCompositeGraphs(graphs);
            return graphs;
        }

        private string HistoryMemberLabel(HistoryCompositeMember member)
        {
            var device = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == member.DeviceId);
            var widget = device == null ? null : device.Widgets.FirstOrDefault(x => x.Id == member.WidgetId);
            string deviceName = device == null || String.IsNullOrWhiteSpace(device.Name) ? member.DeviceId : device.Name;
            string widgetName = widget == null || String.IsNullOrWhiteSpace(widget.Title) ? member.WidgetId : widget.Title;
            return deviceName + " • " + widgetName;
        }

        private string HistoryMemberSummary(HistoryCompositeMember member)
        {
            var device = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == member.DeviceId);
            var widget = device == null ? null : device.Widgets.FirstOrDefault(x => x.Id == member.WidgetId);
            if (_dashboardSnapshot.Devices.Count == 0) return "Восстанавливаем список устройств…";
            if (widget == null) return "Элемент временно недоступен";
            string value = String.IsNullOrWhiteSpace(widget.Value) ? "—" : widget.Value;
            string deviceName = String.IsNullOrWhiteSpace(device.Name) ? "Устройство" : device.Name;
            string widgetName = String.IsNullOrWhiteSpace(widget.Title) ? "Элемент" : widget.Title;
            return deviceName + " • " + widgetName + ": " + value + (widget.Unit ?? "");
        }

        private async Task<List<HistoryCompositeSeries>> LoadHistoryCompositeSeriesAsync(HistoryCompositeGraph graph)
        {
            var members = graph.Members.Take(3).Where(member =>
                _dashboardSnapshot.Devices.Any(device => device.Id == member.DeviceId &&
                    device.Widgets.Any(widget => widget.Id == member.WidgetId)))
                .Select(member => Tuple.Create(HistoryDeviceKey(member.DeviceId), member.WidgetId)).ToList();
            long since = _historyStore.DisplaySince();
            if (graph.ClearedBefore > since) since = graph.ClearedBefore;
            var histories = await _historyStore.LoadManyAsync(members, since, 1200, _historyStore.SamplePeriodMs);
            var result = new List<HistoryCompositeSeries>();
            Color[] palette = {
                Color.FromArgb(255, 33, 150, 243),
                Color.FromArgb(255, 76, 175, 80),
                Color.FromArgb(255, 255, 193, 7)
            };
            foreach (var member in graph.Members.Take(3))
            {
                var device = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == member.DeviceId);
                var widget = device == null ? null : device.Widgets.FirstOrDefault(x => x.Id == member.WidgetId);
                if (widget == null) continue;
                IList<HistoryPoint> points;
                if (!histories.TryGetValue(Tuple.Create(HistoryDeviceKey(member.DeviceId), member.WidgetId), out points))
                    points = new List<HistoryPoint>();
                result.Add(new HistoryCompositeSeries {
                    Label = (String.IsNullOrWhiteSpace(device.Name) ? device.Id : device.Name) + "/" +
                        (String.IsNullOrWhiteSpace(widget.Title) ? widget.Id : widget.Title),
                    Unit = widget.Unit ?? "",
                    Color = palette[result.Count],
                    YAxisGroup = Math.Max(0, Math.Min(2, member.YAxisGroup)),
                    IsOnline = device.Online,
                    Points = points,
                    // A History Sync import can restore samples inside a recorded outage.
                    // Keep the persisted outage and device status, but suppress its chart
                    // marker when this sensor now has archived data for that period.
                    OfflineIntervals = _historyStore.OfflineIntervals(HistoryDeviceKey(member.DeviceId), since)
                        .Where(interval => !points.Any(point =>
                            point.Timestamp >= interval.StartedAt &&
                            (!interval.EndedAt.HasValue || point.Timestamp <= interval.EndedAt.Value)))
                        .ToList()
                });
            }
            return result;
        }

        private static HistoryPoint FindNearestHistoryPoint(IList<HistoryPoint> points, long timestamp)
        {
            if (points == null || points.Count == 0) return null;
            int low = 0, high = points.Count;
            while (low < high)
            {
                int middle = low + (high - low) / 2;
                if (points[middle].Timestamp < timestamp) low = middle + 1;
                else high = middle;
            }
            if (low == 0) return points[0];
            if (low == points.Count) return points[points.Count - 1];
            var before = points[low - 1];
            var after = points[low];
            return timestamp - before.Timestamp <= after.Timestamp - timestamp ? before : after;
        }

        private Tuple<long, long> GetHistoryCompositeTimeRange(IList<HistoryCompositeSeries> series)
        {
            var points = series.SelectMany(item => item.Points).ToList();
            var intervals = series.SelectMany(item => item.OfflineIntervals ?? new List<HistoryOfflineInterval>()).ToList();
            if (points.Count == 0 && intervals.Count == 0) return Tuple.Create(0L, 1L);
            long first = points.Count > 0 ? points.Min(point => point.Timestamp) : intervals.Min(item => item.StartedAt);
            if (intervals.Count > 0) first = Math.Min(first, intervals.Min(item => item.StartedAt));
            long last = points.Count > 0 ? points.Max(point => point.Timestamp) : first;
            foreach (var interval in intervals)
                if (interval.EndedAt.HasValue) last = Math.Max(last, interval.EndedAt.Value);
            if (intervals.Any(item => !item.EndedAt.HasValue))
                last = Math.Max(last, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            if (last <= first) last = first + 1;
            return Tuple.Create(first, last);
        }

        private void DrawHistoryCompositeChart(Canvas chart, IList<HistoryCompositeSeries> series,
            double zoom, long panOffsetMs, long selectedTime)
        {
            chart.Children.Clear();
            double density = AndroidDp.DensityScale;
            double width = chart.Width, height = chart.Height;
            var all = series.SelectMany(x => x.Points).ToList();
            if (all.Count == 0)
            {
                chart.Children.Add(new TextBlock {
                    Text = _dashboardSnapshot.Devices.Count == 0
                        ? "Восстанавливаем данные устройств…"
                        : "Нет данных за выбранный период",
                    FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", Foreground = new SolidColorBrush(Color.FromArgb(255, 189, 189, 189))
                });
                // The canvas already has final dp geometry; scale only its text overlays.
                ApplyTextScaleToTree(chart, false);
                return;
            }
            var timeRange = GetHistoryCompositeTimeRange(series);
            long fullStart = timeRange.Item1;
            long fullEnd = timeRange.Item2;
            long total = Math.Max(1L, fullEnd - fullStart);
            zoom = Math.Max(1.0, Math.Min(20.0, zoom));
            long visibleDuration = Math.Max(1L, (long)(total / zoom));
            long maxPan = Math.Max(0L, total - visibleDuration);
            panOffsetMs = Math.Max(0L, Math.Min(maxPan, panOffsetMs));
            long end = fullEnd - panOffsetMs;
            long start = end - visibleDuration;
            var groups = series.Select(x => x.YAxisGroup).Distinct().OrderBy(x => x).ToList();
            double left = AndroidDp.ToView(28 + Math.Max(0, groups.Count - 1) * 28);
            double right = width - AndroidDp.ToView(12);
            double top = AndroidDp.ToView(34), bottom = height - AndroidDp.ToView(28);
            if (right <= left || bottom <= top) return;
            var muted = new SolidColorBrush(Color.FromArgb(255, 189, 189, 189));
            var grid = new SolidColorBrush(Color.FromArgb(255, 80, 80, 80));
            for (int i = 0; i <= 4; i++)
            {
                double y = top + (bottom - top) * i / 4.0;
                chart.Children.Add(new Line { X1 = left, X2 = right, Y1 = y, Y2 = y, Stroke = grid, StrokeThickness = density });
            }
            foreach (var group in groups)
            {
                var groupSeries = series.Where(x => x.YAxisGroup == group).ToList();
                var values = groupSeries.SelectMany(x => x.Points).Select(x => x.Value).ToList();
                if (values.Count == 0) continue;
                double min = values.Min(), max = values.Max();
                double valueSpan = Math.Abs(max - min) < 0.000001 ? 1.0 : max - min;
                int axisIndex = groups.IndexOf(group);
                double axisX = AndroidDp.ToView(20 + axisIndex * 28);
                var axisColor = new SolidColorBrush(groupSeries[0].Color);
                foreach (var axisLabel in new[] {
                    Tuple.Create(max.ToString("0.00", CultureInfo.InvariantCulture), top - AndroidDp.ToView(5)),
                    Tuple.Create(min.ToString("0.00", CultureInfo.InvariantCulture), bottom - AndroidDp.ToView(8))
                })
                {
                    var label = new TextBlock {
                        Text = axisLabel.Item1,
                        Width = AndroidDp.ToView(25),
                        TextAlignment = Windows.UI.Xaml.TextAlignment.Right,
                        FontSize = AndroidDp.ToSp(8, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:8", Foreground = axisColor
                    };
                    Canvas.SetLeft(label, axisX - AndroidDp.ToView(27));
                    Canvas.SetTop(label, axisLabel.Item2);
                    chart.Children.Add(label);
                }
                chart.Children.Add(new Line { X1 = axisX, X2 = axisX, Y1 = top, Y2 = bottom, Stroke = axisColor, StrokeThickness = density });
                foreach (var item in groupSeries)
                {
                    double yOffset = groups.Count > 1
                        ? (groups.IndexOf(item.YAxisGroup) - (groups.Count - 1) / 2.0) * AndroidDp.ToView(3)
                        : 0;
                    var orderedPoints = item.Points;
                    if (orderedPoints.Count > 0)
                    {
                        int firstVisible = 0;
                        while (firstVisible < orderedPoints.Count && orderedPoints[firstVisible].Timestamp < start) firstVisible++;
                        int fromIndex = Math.Max(0, firstVisible - 1);
                        int toIndex = firstVisible;
                        while (toIndex < orderedPoints.Count && orderedPoints[toIndex].Timestamp <= end) toIndex++;
                        if (toIndex < orderedPoints.Count) toIndex++;

                        // Resolve closed OFFLINE gaps against this sensor's own samples,
                        // matching LegacyMultiChartRenderCache on Android.
                        var bridgeAfterPointIndices = new HashSet<int>();
                        foreach (var outage in item.OfflineIntervals ?? new List<HistoryOfflineInterval>())
                        {
                            if (!outage.EndedAt.HasValue) continue;
                            int beforeIndex = -1;
                            for (int pointIndex = 0; pointIndex < orderedPoints.Count; pointIndex++)
                            {
                                if (orderedPoints[pointIndex].Timestamp <= outage.StartedAt) beforeIndex = pointIndex;
                                else break;
                            }
                            int afterIndex = 0;
                            while (afterIndex < orderedPoints.Count &&
                                orderedPoints[afterIndex].Timestamp < outage.EndedAt.Value) afterIndex++;
                            if (beforeIndex < 0 || afterIndex >= orderedPoints.Count || afterIndex <= beforeIndex) continue;
                            if (orderedPoints[afterIndex].Timestamp < start ||
                                orderedPoints[beforeIndex].Timestamp > end) continue;
                            bridgeAfterPointIndices.Add(beforeIndex);
                            fromIndex = Math.Min(fromIndex, beforeIndex);
                            toIndex = Math.Max(toIndex, afterIndex + 1);
                        }

                        var offlineBridgeElements = new List<Windows.UI.Xaml.UIElement>();
                        var seriesSegments = new List<Polyline>();
                        Polyline currentSegment = null;
                        int previousPointIndex = -1;
                        double previousX = 0, previousY = 0;
                        double plotWidth = right - left;
                        double plotDuration = Math.Max(1L, end - start);
                        double bridgeRadius = AndroidDp.ToView(2.5);
                        var offlineBrush = new SolidColorBrush(Color.FromArgb(255, 158, 158, 158));

                        for (int pointIndex = fromIndex; pointIndex < toIndex; pointIndex++)
                        {
                            var point = orderedPoints[pointIndex];
                            double x = left + plotWidth * (point.Timestamp - start) / plotDuration;
                            double y = Math.Max(top, Math.Min(bottom,
                                bottom - (point.Value - min) * (bottom - top) / valueSpan + yOffset));

                            if (previousPointIndex >= 0 && bridgeAfterPointIndices.Contains(previousPointIndex))
                            {
                                if (currentSegment != null && currentSegment.Points.Count > 1)
                                    seriesSegments.Add(currentSegment);

                                // The colored path ends before the outage; gray connects recovery endpoints.
                                offlineBridgeElements.Add(new Line {
                                    X1 = previousX, Y1 = previousY, X2 = x, Y2 = y,
                                    Stroke = offlineBrush,
                                    StrokeThickness = AndroidDp.ToView(5)
                                });
                                var startCap = new Ellipse {
                                    Width = bridgeRadius * 2, Height = bridgeRadius * 2, Fill = offlineBrush
                                };
                                Canvas.SetLeft(startCap, previousX - bridgeRadius);
                                Canvas.SetTop(startCap, previousY - bridgeRadius);
                                offlineBridgeElements.Add(startCap);
                                var endCap = new Ellipse {
                                    Width = bridgeRadius * 2, Height = bridgeRadius * 2, Fill = offlineBrush
                                };
                                Canvas.SetLeft(endCap, x - bridgeRadius);
                                Canvas.SetTop(endCap, y - bridgeRadius);
                                offlineBridgeElements.Add(endCap);

                                currentSegment = null;
                            }

                            if (currentSegment == null)
                            {
                                currentSegment = new Polyline {
                                    Stroke = new SolidColorBrush(item.Color),
                                    StrokeThickness = AndroidDp.ToView(2.2)
                                };
                            }
                            currentSegment.Points.Add(new Windows.Foundation.Point(x, y));
                            previousPointIndex = pointIndex;
                            previousX = x;
                            previousY = y;
                        }

                        if (currentSegment != null && currentSegment.Points.Count > 1)
                            seriesSegments.Add(currentSegment);

                        // Android draws the gray bridge before the separate colored path segments.
                        foreach (var bridgeElement in offlineBridgeElements) chart.Children.Add(bridgeElement);
                        foreach (var segment in seriesSegments) chart.Children.Add(segment);

                        if (toIndex - fromIndex == 1)
                        {
                            double x = left + plotWidth * (orderedPoints[0].Timestamp - start) / plotDuration;
                            double y = Math.Max(top, Math.Min(bottom,
                                bottom - (orderedPoints[0].Value - min) * (bottom - top) / valueSpan + yOffset));
                            var dot = new Ellipse {
                                Width = AndroidDp.ToView(6), Height = AndroidDp.ToView(6),
                                Fill = new SolidColorBrush(item.Color)
                            };
                            Canvas.SetLeft(dot, x - dot.Width / 2);
                            Canvas.SetTop(dot, y - dot.Height / 2);
                            chart.Children.Add(dot);
                        }
                    }
                }
            }
            if (selectedTime >= start && selectedTime <= end)
            {
                double x = left + (right - left) * (selectedTime - start) / (double)Math.Max(1L, end - start);
                chart.Children.Add(new Line { X1 = x, X2 = x, Y1 = top, Y2 = bottom,
                    Stroke = new SolidColorBrush(Color.FromArgb(255, 255, 82, 82)), StrokeThickness = AndroidDp.ToView(1.5) });
            }
            string startLabel = DateTimeOffset.FromUnixTimeMilliseconds(start).ToLocalTime().ToString("dd.MM HH:mm");
            string middleLabel = DateTimeOffset.FromUnixTimeMilliseconds(start + (end - start) / 2).ToLocalTime().ToString("dd.MM HH:mm");
            string endLabel = DateTimeOffset.FromUnixTimeMilliseconds(end).ToLocalTime().ToString("dd.MM HH:mm");
            foreach (var item in new[] {
                Tuple.Create(startLabel, left),
                Tuple.Create(middleLabel, (left + right) / 2 - AndroidDp.ToView(28)),
                Tuple.Create(endLabel, right - AndroidDp.ToView(70))
            })
            {
                var label = new TextBlock { Text = item.Item1, FontSize = AndroidDp.ToSp(8, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:8", Foreground = muted };
                Canvas.SetLeft(label, item.Item2); Canvas.SetTop(label, bottom + AndroidDp.ToView(13)); chart.Children.Add(label);
            }
            for (int i = 0; i < series.Count; i++)
            {
                var item = series[i];
                var marker = new Ellipse {
                    Width = AndroidDp.ToView(7), Height = AndroidDp.ToView(7),
                    Fill = new SolidColorBrush(item.Color)
                };
                Canvas.SetLeft(marker, AndroidDp.ToView(12) + i * AndroidDp.ToView(112));
                Canvas.SetTop(marker, AndroidDp.ToView(19.5));
                chart.Children.Add(marker);
                var legend = new TextBlock {
                    Text = (item.Label.Split('/').LastOrDefault() ?? "").Trim() +
                        (String.IsNullOrWhiteSpace(item.Unit) ? "" : " (" + item.Unit + ")"),
                    FontSize = AndroidDp.ToSp(9, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:9", Foreground = muted,
                    TextTrimming = Windows.UI.Xaml.TextTrimming.CharacterEllipsis,
                    Width = AndroidDp.ToView(96)
                };
                Canvas.SetLeft(legend, AndroidDp.ToView(19) + i * AndroidDp.ToView(112));
                Canvas.SetTop(legend, AndroidDp.ToView(17));
                chart.Children.Add(legend);
            }
            // All chart geometry above is already converted from Android dp to view units.
            // Apply text sizing only; a full layout pass would multiply widths/heights again.
            ApplyTextScaleToTree(chart, false);
        }

        private async Task<Tuple<DeviceModel, WidgetModel>> ShowHistoryWidgetChoiceDialogAsync(
            string title, List<Tuple<DeviceModel, WidgetModel>> choices)
        {
            if (choices == null || choices.Count == 0) return null;
            var content = new StackPanel();
            var sorted = choices
                .OrderBy(x => String.IsNullOrWhiteSpace(x.Item2.Page) ? "Основная" : x.Item2.Page)
                .ThenBy(x => x.Item2.Order).ThenBy(x => x.Item2.Title).ThenBy(x => x.Item1.Id).ToList();
            var dialog = new ContentDialog { Title = title, SecondaryButtonText = "Отмена" };
            Tuple<DeviceModel, WidgetModel> selectedChoice = null;
            foreach (var pageGroup in sorted.GroupBy(x =>
                String.IsNullOrWhiteSpace(x.Item2.Page) ? "Основная" : x.Item2.Page))
            {
                content.Children.Add(new TextBlock {
                    Text = pageGroup.Key, FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 189, 189, 189)),
                    Margin = new Thickness(4, 8, 4, 6)
                });
                foreach (var choice in pageGroup)
                {
                    var device = choice.Item1;
                    var widget = choice.Item2;
                    string type = (widget.Type ?? "").Trim().ToUpperInvariant();
                    string glyph = type == "TOGGLE" ? "◉" : type == "BUTTON" ? "●" :
                        type == "INPUT" ? "⌨" : type == "STATUS" ? "◉" : "🌡";
                    var details = new StackPanel();
                    details.Children.Add(new TextBlock {
                        Text = String.IsNullOrWhiteSpace(widget.Title) ? widget.Id : widget.Title,
                        FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                        Margin = new Thickness(0, 0, 0, 2),
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
                        TextWrapping = TextWrapping.Wrap
                    });
                    string secondary = widget.Id + "  •  " +
                        (String.IsNullOrWhiteSpace(device.Name) ? "ESP32" : device.Name);
                    if (!String.IsNullOrWhiteSpace(widget.Value)) secondary += "  •  " + widget.Value + (widget.Unit ?? "");
                    details.Children.Add(new TextBlock {
                        Text = secondary, FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 207, 216, 227)),
                        TextWrapping = TextWrapping.Wrap
                    });
                    var row = new Grid { VerticalAlignment = VerticalAlignment.Center };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(38) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    var iconText = new TextBlock {
                        Text = glyph, FontSize = AndroidDp.ToView(22), Tag = "AndroidDpIcon:22",
                        TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255))
                    };
                    Grid.SetColumn(iconText, 0);
                    Grid.SetColumn(details, 1);
                    row.Children.Add(iconText);
                    row.Children.Add(details);
                    var card = new Border {
                        Background = new SolidColorBrush(Color.FromArgb(255, 41, 46, 54)),
                        CornerRadius = new CornerRadius(14),
                        Padding = new Thickness(14, 10,
                            14, 10),
                        Child = row
                    };
                    card.Tapped += (sender, args) => { selectedChoice = choice; dialog.Hide(); };
                    content.Children.Add(card);
                }
            }
            dialog.Content = new ScrollViewer {
                Content = content, MaxHeight = 420,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            await ShowAndroidDialogAsync(dialog);
            return selectedChoice;
        }

        private async Task ShowHistoryGraphSettingsAsync(string graphId, Action refresh)
        {
            var graphs = LoadHistoryCompositeGraphs();
            var graph = graphs.FirstOrDefault(x => x.Id == graphId);
            if (graph == null) return;
            var actions = new List<string>();
            if (graph.Members.Count < 3) actions.Add("＋ Добавить элемент");
            actions.Add("Очистить историю этого графика");
            actions.Add("Удалить график");
            foreach (var member in graph.Members) actions.Add("Элемент: " + HistoryMemberLabel(member));
            // Android presents these commands as a visible list, not a collapsed spinner.
            var picker = new ListView {
                SelectionMode = ListViewSelectionMode.Single,
                IsItemClickEnabled = false,
                MaxHeight = 320,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            foreach (var action in actions) picker.Items.Add(action);
            picker.SelectedIndex = 0;
            var dialog = new ContentDialog { Title = graph.Title, Content = picker, PrimaryButtonText = "Открыть", SecondaryButtonText = "Закрыть" };
            if (await ShowAndroidDialogAsync(dialog) != ContentDialogResult.Primary) return;
            int selectedIndex = picker.SelectedIndex;
            string selectedAction = selectedIndex >= 0 && selectedIndex < actions.Count ? actions[selectedIndex] : "";
            if (selectedAction == "＋ Добавить элемент")
            {
                var choices = GetHistoryWidgetChoices().Where(choice =>
                    !graph.Members.Any(member => member.DeviceId == choice.Item1.Id && member.WidgetId == choice.Item2.Id)).ToList();
                if (choices.Count == 0) { StatusText.Text = "Все доступные элементы уже добавлены в этот график."; return; }
                var selected = await ShowHistoryWidgetChoiceDialogAsync("Добавить элемент", choices);
                if (selected == null || graph.Members.Any(x =>
                    x.DeviceId == selected.Item1.Id && x.WidgetId == selected.Item2.Id)) return;
                graph.Members.Add(new HistoryCompositeMember {
                    DeviceId = HistoryDeviceKey(selected.Item1.Id), WidgetId = selected.Item2.Id,
                    YAxisGroup = Math.Min(2, graph.Members.Count)
                });
                SaveHistoryCompositeGraphs(graphs);
                refresh();
                return;
            }
            if (selectedAction == "Очистить историю этого графика")
            {
                var confirm = new ContentDialog {
                    Title = "Очистить график?",
                    Content = "Точки будут скрыты только в этом графике. История датчиков останется доступна другим графикам.",
                    PrimaryButtonText = "Очистить", SecondaryButtonText = "Отмена"
                };
                if (await ShowAndroidDialogAsync(confirm) == ContentDialogResult.Primary)
                {
                    graph.ClearedBefore = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    SaveHistoryCompositeGraphs(graphs);
                    refresh();
                }
                return;
            }
            if (selectedAction == "Удалить график")
            {
                var confirm = new ContentDialog {
                    Title = "Удалить график?",
                    Content = "Будет удалена только карточка графика. Архив измерений датчиков сохранится.",
                    PrimaryButtonText = "Удалить", SecondaryButtonText = "Отмена"
                };
                if (await ShowAndroidDialogAsync(confirm) == ContentDialogResult.Primary)
                {
                    SaveHistoryCompositeGraphs(graphs.Where(x => x.Id != graphId).ToList());
                    _historyViewportStates.Remove(graphId);
                    if (_expandedHistoryGraphId == graphId) _expandedHistoryGraphId = null;
                    refresh();
                }
                return;
            }
            if (selectedAction.StartsWith("Элемент: ", StringComparison.Ordinal))
            {
                int memberIndex = selectedIndex - (actions.Count - graph.Members.Count);
                var member = graph.Members.ElementAtOrDefault(memberIndex);
                if (member == null) return;
                var currentGraphs = LoadHistoryCompositeGraphs();
                var current = currentGraphs.FirstOrDefault(x => x.Id == graphId);
                var currentMember = current == null ? null : current.Members.FirstOrDefault(x =>
                    x.DeviceId == member.DeviceId && x.WidgetId == member.WidgetId);
                if (currentMember == null) return;
                var memberActions = new ListView {
                    SelectionMode = ListViewSelectionMode.Single,
                    IsItemClickEnabled = false,
                    MaxHeight = 160,
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                memberActions.Items.Add("Убрать элемент");
                memberActions.Items.Add("Ось Y: Ось " + (currentMember.YAxisGroup + 1));
                memberActions.SelectedIndex = 0;
                var memberDialog = new ContentDialog {
                    Title = HistoryMemberLabel(member), Content = memberActions,
                    PrimaryButtonText = "Открыть", SecondaryButtonText = "Отмена"
                };
                if (await ShowAndroidDialogAsync(memberDialog) == ContentDialogResult.Primary)
                {
                    if (memberActions.SelectedIndex == 0)
                    {
                        current.Members.RemoveAll(x => x.DeviceId == member.DeviceId && x.WidgetId == member.WidgetId);
                        if (current.Members.Count == 0)
                        {
                            currentGraphs.Remove(current);
                            _historyViewportStates.Remove(graphId);
                        }
                        SaveHistoryCompositeGraphs(currentGraphs);
                        refresh();
                    }
                    else if (memberActions.SelectedIndex == 1)
                    {
                        var axisChoices = new ListView {
                            SelectionMode = ListViewSelectionMode.Single,
                            IsItemClickEnabled = false,
                            MaxHeight = 180,
                            HorizontalAlignment = HorizontalAlignment.Stretch
                        };
                        for (int n = 0; n < 3; n++) axisChoices.Items.Add("Ось " + (n + 1));
                        axisChoices.SelectedIndex = Math.Max(0, Math.Min(2, currentMember.YAxisGroup));
                        var axisDialog = new ContentDialog {
                            Title = "Ось Y: " + HistoryMemberLabel(member),
                            Content = axisChoices,
                            PrimaryButtonText = "Выбрать",
                            SecondaryButtonText = "Отмена"
                        };
                        if (await ShowAndroidDialogAsync(axisDialog) == ContentDialogResult.Primary &&
                            axisChoices.SelectedIndex >= 0)
                        {
                            currentMember.YAxisGroup = axisChoices.SelectedIndex;
                            SaveHistoryCompositeGraphs(currentGraphs);
                            refresh();
                        }
                    }
                }
            }
        }

        private async void ShowHistory()
        {
            if (_historyCompositeRefreshTimer != null)
            {
                _historyCompositeRefreshTimer.Stop();
                _historyCompositeRefreshTimer.Tick -= HistoryCompositeRefreshTimer_Tick;
                _historyCompositeRefreshTimer = null;
            }
            _historyCompositeRefreshCallbacks.Clear();
            SetSection("История", "История измерений", "Составные графики, запись телеметрии и сроки хранения.");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();
            var root = new StackPanel { Margin = new Thickness(0) };
            root.Children.Add(new TextBlock {
                Text = "История", FontSize = AndroidDp.ToSp(24, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:24", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244)),
                Margin = new Thickness(0, 2, 0, 8)
            });
            var graphs = MigrateHistorySensorGraphs(LoadHistoryCompositeGraphs());
            var devices = _dashboardSnapshot.Devices.ToList();
            _historyInventoryWasEmpty = devices.Count == 0;
            _historyInventoryFingerprint = BuildHistoryInventoryFingerprint();

            root.Children.Add(new TextBlock { Text = "Составные графики", FontSize = AndroidDp.ToSp(17, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:17", FontWeight = Windows.UI.Text.FontWeights.SemiBold });
            var createGraph = AndroidOutlinedButton("＋ Создать график из элементов");
            createGraph.HorizontalAlignment = HorizontalAlignment.Stretch;
            createGraph.Click += async (s, e) => {
                var choices = GetHistoryWidgetChoices();
                if (choices.Count == 0) { StatusText.Text = "Нет доступных числовых или бинарных элементов."; return; }
                var selected = await ShowHistoryWidgetChoiceDialogAsync("Первый элемент графика", choices);
                if (selected == null) return;
                var current = LoadHistoryCompositeGraphs();
                string id = "multi-" + Guid.NewGuid().ToString("N");
                current.Add(new HistoryCompositeGraph {
                    Id = id, Title = "График " + (current.Count + 1),
                    Members = new List<HistoryCompositeMember> { new HistoryCompositeMember { DeviceId = selected.Item1.Id, WidgetId = selected.Item2.Id, YAxisGroup = 0 } }
                });
                SaveHistoryCompositeGraphs(current);
                _expandedHistoryGraphId = id;
                ShowHistory();
            };
            root.Children.Add(createGraph);

            var restoreHistory = AndroidOutlinedButton("↻ Восстановить историю с других устройств");
            restoreHistory.HorizontalAlignment = HorizontalAlignment.Stretch;
            restoreHistory.Click += async (sender, args) =>
            {
                restoreHistory.IsEnabled = false;
                try
                {
                    bool started = await _historySync.RequestManualRestoreAsync();
                    StatusText.Text = started
                        ? "Запрос отправлен. Восстановление истории запущено на этом устройстве."
                        : "Не удалось запустить восстановление истории. Проверьте подключение MQTT.";
                }
                catch (Exception ex)
                {
                    StatusText.Text = "Ошибка запуска восстановления истории: " + ex.Message;
                }
                finally
                {
                    restoreHistory.IsEnabled = true;
                }
            };
            root.Children.Add(restoreHistory);

            foreach (var graph in graphs)
            {
                var cardContent = new StackPanel();
                var header = new StackPanel();
                var title = new TextBlock { Text = graph.Title, FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16", FontWeight = Windows.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 3) };
                var summary = new TextBlock {
                    Text = String.Join("  |  ", graph.Members.Select(HistoryMemberSummary)),
                    FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12", TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178))
                };
                header.Children.Add(title); header.Children.Add(summary);
                header.Tapped += (sender, args) => {
                    _expandedHistoryGraphId = _expandedHistoryGraphId == graph.Id ? null : graph.Id;
                    ShowHistory();
                };
                header.RightTapped += async (sender, args) => await ShowHistoryGraphSettingsAsync(graph.Id, ShowHistory);
                cardContent.Children.Add(header);
                if (_expandedHistoryGraphId == graph.Id)
                {
                    var chart = new Canvas {
                        Width = Math.Max(1, DashboardHost.ActualWidth - AndroidDp.ToView(24)),
                        Height = AndroidDp.ToView(_androidDimensions != null ? _androidDimensions.ChartHeightDp : 220),
                        Background = new SolidColorBrush(Color.FromArgb(255, 32, 32, 32)),
                        Tag = "AndroidDpScaled",
                        ManipulationMode = Windows.UI.Xaml.Input.ManipulationModes.TranslateX | Windows.UI.Xaml.Input.ManipulationModes.Scale
                    };
                    _historyChart = chart;
                    _historyChartScroll = null;
                    var chartInfo = new TextBlock { Text = "Выбери точку на временной шкале", FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)) };
                    chart.RightTapped += async (sender, args) => await ShowHistoryGraphSettingsAsync(graph.Id, ShowHistory);
                    List<HistoryCompositeSeries> series = await LoadHistoryCompositeSeriesAsync(graph);
                    List<HistoryPoint> allPoints = series.SelectMany(x => x.Points).ToList();
                    HistoryViewportState viewport;
                    if (!_historyViewportStates.TryGetValue(graph.Id, out viewport))
                    {
                        viewport = new HistoryViewportState {
                            Zoom = 1.0,
                            PanOffsetMs = 0,
                            SelectedTime = allPoints.Count == 0 ? 0 : allPoints.Max(x => x.Timestamp)
                        };
                        _historyViewportStates[graph.Id] = viewport;
                    }
                    double zoom = viewport.Zoom;
                    long pan = viewport.PanOffsetMs;
                    long selectedTime = viewport.SelectedTime;
                    Action saveViewport = () => {
                        viewport.Zoom = zoom;
                        viewport.PanOffsetMs = pan;
                        viewport.SelectedTime = selectedTime;
                    };
                    Action redraw = () => DrawHistoryCompositeChart(chart, series, zoom, pan, selectedTime);
                    chart.SizeChanged += (sender, args) => redraw();
                    Action updateSelectionInfo = () => {
                        if (selectedTime <= 0) { chartInfo.Text = "Пока нет сохранённых измерений."; return; }
                        var lines = new List<string> {
                            DateTimeOffset.FromUnixTimeMilliseconds(selectedTime).ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss")
                        };
                        foreach (var item in series)
                        {
                            var nearest = FindNearestHistoryPoint(item.Points, selectedTime);
                            lines.Add(item.Label + ": " + (nearest == null ? "нет данных" : nearest.RawValue + item.Unit));
                        }
                        chartInfo.Text = String.Join("\n", lines);
                    };
                    updateSelectionInfo();
                    chart.ManipulationDelta += (sender, args) => {
                        if (allPoints.Count < 2) return;
                        var range = GetHistoryCompositeTimeRange(series);
                        long span = Math.Max(1L, range.Item2 - range.Item1);
                        long visible = Math.Max(1L, (long)(span / zoom));
                        if (Math.Abs(args.Delta.Translation.X) > 0.1)
                            pan = Math.Max(0L, Math.Min(Math.Max(0L, span - visible),
                                pan + (long)(args.Delta.Translation.X / Math.Max(1.0, chart.Width) * visible)));
                        if (args.Delta.Scale > 0 && Math.Abs(args.Delta.Scale - 1.0) > 0.01)
                            zoom = Math.Max(1.0, Math.Min(20.0, zoom * args.Delta.Scale));
                        saveViewport();
                        redraw();
                    };
                    chart.PointerWheelChanged += (sender, args) => {
                        if (allPoints.Count < 2) return;
                        long span = Math.Max(1L, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - allPoints.Min(x => x.Timestamp));
                        double factor = args.GetCurrentPoint(chart).Properties.MouseWheelDelta > 0 ? 1.2 : 1.0 / 1.2;
                        zoom = Math.Max(1.0, Math.Min(20.0, zoom * factor));
                        long visible = Math.Max(1L, (long)(span / zoom));
                        pan = Math.Max(0L, Math.Min(Math.Max(0L, span - visible), pan));
                        saveViewport();
                        redraw();
                    };
                    chart.Tapped += (sender, args) => {
                        if (allPoints.Count == 0) return;
                        var position = args.GetPosition(chart);
                        var range = GetHistoryCompositeTimeRange(series);
                        long first = range.Item1;
                        long last = range.Item2;
                        long span = Math.Max(1L, last - first), visible = Math.Max(1L, (long)(span / zoom));
                        long end = last - pan, start = end - visible;
                        int axisCount = series.Select(x => x.YAxisGroup).Distinct().Count();
                        double left = 28 + Math.Max(0, axisCount - 1) * 28, right = chart.Width - 12;
                        double fraction = Math.Max(0, Math.Min(1, (position.X - left) / Math.Max(1, right - left)));
                        if (position.X < left || position.X > right) return;
                        selectedTime = start + (long)((end - start) * fraction);
                        saveViewport();
                        updateSelectionInfo();
                        redraw();
                    };
                    redraw();
                    _historyCompositeRefreshCallbacks.Add(async () => {
                        summary.Text = String.Join("  |  ", graph.Members.Select(HistoryMemberSummary));
                        var updated = await LoadHistoryCompositeSeriesAsync(graph);
                        if (updated.Count == 0 && series.Any(x => x.Points.Count > 0)) return;
                        series = updated;
                        allPoints = series.SelectMany(x => x.Points).ToList();
                        if (allPoints.Count > 0)
                        {
                            var refreshedRange = GetHistoryCompositeTimeRange(series);
                            long first = refreshedRange.Item1, last = refreshedRange.Item2;
                            if (selectedTime == 0) selectedTime = last;
                            selectedTime = Math.Max(first, Math.Min(last, selectedTime));
                            long span = Math.Max(1L, last - first);
                            long visible = Math.Max(1L, (long)(span / zoom));
                            pan = Math.Max(0L, Math.Min(Math.Max(0L, span - visible), pan));
                        }
                        saveViewport();
                        updateSelectionInfo();
                        redraw();
                    });
                    cardContent.Children.Add(chart);
                    cardContent.Children.Add(chartInfo);
                    var settings = AndroidTextButton("⚙ Настройки графика");
                    settings.HorizontalAlignment = HorizontalAlignment.Left;
                    settings.Click += async (s, e) => await ShowHistoryGraphSettingsAsync(graph.Id, ShowHistory);
                    cardContent.Children.Add(settings);
                    var exportGraph = AndroidOutlinedButton("Экспортировать график CSV");
                    exportGraph.HorizontalAlignment = HorizontalAlignment.Stretch;
                    exportGraph.Click += async (s, e) => {
                        if (allPoints.Count == 0) { chartInfo.Text = "Нет точек для экспорта."; return; }
                        try
                        {
                            var picker = new Windows.Storage.Pickers.FileSavePicker();
                            picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads;
                            picker.FileTypeChoices.Add("CSV", new List<string> { ".csv" });
                            picker.SuggestedFileName = "history-" + DateTime.Now.ToString("yyyyMMdd-HHmm");
                            var file = await picker.PickSaveFileAsync();
                            if (file == null) return;
                            var csv = new StringBuilder();
                            csv.AppendLine("timestamp_utc,series,value,raw_value,unit");
                            foreach (var item in series)
                                foreach (var point in item.Points)
                                    csv.Append(EscapeCsv(DateTimeOffset.FromUnixTimeMilliseconds(point.Timestamp).UtcDateTime.ToString("o"))).Append(',')
                                        .Append(EscapeCsv(item.Label)).Append(',')
                                        .Append(point.Value.ToString("R", CultureInfo.InvariantCulture)).Append(',')
                                        .Append(EscapeCsv(point.RawValue)).Append(',')
                                        .Append(EscapeCsv(item.Unit)).AppendLine();
                            await Windows.Storage.FileIO.WriteTextAsync(file, csv.ToString());
                            chartInfo.Text = "Экспортировано точек: " + allPoints.Count + " • " + file.Name;
                        }
                        catch (Exception ex) { chartInfo.Text = "Ошибка экспорта: " + ex.Message; }
                    };
                    cardContent.Children.Add(exportGraph);
                }
                var card = new Border {
                    Background = new SolidColorBrush(Color.FromArgb(255, 32, 32, 32)),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 102, 102, 102)),
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(12, 9, 12, 9),
                    Margin = new Thickness(0, 0, 0, 8),
                    Child = cardContent
                };
                root.Children.Add(card);
            }
            if (graphs.Count == 0)
                root.Children.Add(new TextBlock { Text = "Нет числовых виджетов. Подключитесь к MQTT и дождитесь CONFIG/STATE.", TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14" });

            var settingsHeader = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
            var settingsLabel = new TextBlock {
                Text = _historySettingsExpanded ? "Настройки графиков" : "Настройки скрыты",
                FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178))
            };
            var settingsToggle = AndroidTextButton(_historySettingsExpanded ? "Скрыть" : "⚙ Настройки");
            settingsToggle.Click += (s, e) => { _historySettingsExpanded = !_historySettingsExpanded; ShowHistory(); };
            settingsHeader.Children.Add(settingsLabel); settingsHeader.Children.Add(settingsToggle);
            root.Children.Add(settingsHeader);
            var settingsPanel = new StackPanel { Visibility = _historySettingsExpanded ? Visibility.Visible : Visibility.Collapsed };
            Action<string, List<Tuple<long, string>>, long, Action<long>> addHistoryChoiceRow =
                (title, choices, currentValue, onChoose) =>
            {
                var selected = choices.FirstOrDefault(item => item.Item1 == currentValue) ?? choices[0];
                var row = new Grid { Margin = new Thickness(0, 4, 0, 0) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(new TextBlock {
                    Text = title, FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", VerticalAlignment = VerticalAlignment.Center,
                    TextWrapping = TextWrapping.Wrap
                });
                var choose = AndroidOutlinedButton(selected.Item2);
                choose.HorizontalAlignment = HorizontalAlignment.Right;
                choose.Click += async (sender, args) =>
                {
                    var picker = new ListView {
                        SelectionMode = ListViewSelectionMode.Single,
                        IsItemClickEnabled = true,
                        MaxHeight = 420,
                        HorizontalAlignment = HorizontalAlignment.Stretch
                    };
                    foreach (var choice in choices) picker.Items.Add(choice.Item2);
                    var dialog = new ContentDialog { Content = picker, SecondaryButtonText = "Отмена" };
                    long? pickedValue = null;
                    picker.ItemClick += (itemSender, itemArgs) =>
                    {
                        int index = picker.Items.IndexOf(itemArgs.ClickedItem);
                        if (index >= 0 && index < choices.Count)
                        {
                            pickedValue = choices[index].Item1;
                            dialog.Hide();
                        }
                    };
                    await ShowAndroidDialogAsync(dialog);
                    if (pickedValue.HasValue)
                    {
                        onChoose(pickedValue.Value);
                        ShowHistory();
                    }
                };
                Grid.SetColumn(choose, 1);
                row.Children.Add(choose);
                settingsPanel.Children.Add(row);
            };
            addHistoryChoiceRow("Период измерения:", new List<Tuple<long, string>> {
                Tuple.Create(1000L, "1 сек"), Tuple.Create(5000L, "5 сек"), Tuple.Create(10000L, "10 сек"),
                Tuple.Create(30000L, "30 сек"), Tuple.Create(60000L, "1 мин"), Tuple.Create(300000L, "5 мин"),
                Tuple.Create(600000L, "10 мин"), Tuple.Create(1800000L, "30 мин"), Tuple.Create(3600000L, "1 час")
            }, _historyStore.SamplePeriodMs, value => _historyStore.SetSamplePeriod(Convert.ToInt32(value)));
            addHistoryChoiceRow("Показывать на графике:", new List<Tuple<long, string>> {
                Tuple.Create(3600000L, "1 час"), Tuple.Create(21600000L, "6 часов"), Tuple.Create(43200000L, "12 часов"),
                Tuple.Create(86400000L, "Сегодня"), Tuple.Create(259200000L, "3 дня"), Tuple.Create(604800000L, "7 дней"),
                Tuple.Create(2592000000L, "30 дней"), Tuple.Create(0L, "Весь срок")
            }, _historyStore.DisplayPeriodMs, value => _historyStore.SetDisplayPeriod(value));
            addHistoryChoiceRow("Хранить историю:", new List<Tuple<long, string>> {
                Tuple.Create(1L, "1 день"), Tuple.Create(3L, "3 дня"), Tuple.Create(7L, "7 дней"),
                Tuple.Create(14L, "14 дней"), Tuple.Create(30L, "30 дней"), Tuple.Create(90L, "90 дней"),
                Tuple.Create(180L, "180 дней"), Tuple.Create(365L, "365 дней"), Tuple.Create(0L, "Всегда")
            }, _historyStore.RetentionDays, value => _historyStore.SetRetentionDays(Convert.ToInt32(value)));
            settingsPanel.Children.Add(new TextBlock {
                Text = "История записывается в отдельный файл для каждого элемента и каждого календарного дня. По умолчанию хранение — 30 дней.",
                FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 4)
            });
            settingsPanel.Children.Add(new TextBlock { Text = "Точки записываются таймером независимо от частоты MQTT. По умолчанию — каждые 10 секунд.", FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 4) });
            int savedAutoExport = 0;
            try
            {
                object rawAutoExport;
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue("history_auto_word_export_period", out rawAutoExport))
                    Int32.TryParse(Convert.ToString(rawAutoExport), out savedAutoExport);
            }
            catch { }
            savedAutoExport = Math.Max(0, Math.Min(3, savedAutoExport));
            string[] autoExportNames = { "Никогда", "1 день", "Неделя", "Месяц" };
            var autoExportButton = AndroidOutlinedButton(autoExportNames[savedAutoExport]);
            autoExportButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            autoExportButton.Click += async (s, e) => {
                var picker = new ListView {
                    SelectionMode = ListViewSelectionMode.Single,
                    IsItemClickEnabled = true,
                    MaxHeight = 220,
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                foreach (var name in autoExportNames) picker.Items.Add(name);
                var dialog = new ContentDialog {
                    Title = "Период автоматического экспорта Word",
                    Content = picker,
                    SecondaryButtonText = "Отмена"
                };
                int? selectedPeriod = null;
                picker.ItemClick += (itemSender, itemArgs) =>
                {
                    int index = picker.Items.IndexOf(itemArgs.ClickedItem);
                    if (index >= 0 && index < autoExportNames.Length)
                    {
                        selectedPeriod = index;
                        dialog.Hide();
                    }
                };
                await ShowAndroidDialogAsync(dialog);
                if (selectedPeriod.HasValue)
                {
                    ApplicationData.Current.LocalSettings.Values["history_auto_word_export_period"] = selectedPeriod.Value;
                    ShowHistory();
                }
            };
            settingsPanel.Children.Add(new TextBlock { Text = "Период автоэкспорта Word", FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14" });
            settingsPanel.Children.Add(autoExportButton);
            settingsPanel.Children.Add(new TextBlock {
                Text = "Автоэкспорт сохраняет DOCX во внутреннюю папку приложения и выполняется, пока приложение активно. Приостановка Windows может отложить экспорт.",
                FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 4)
            });
            var exportWord = AndroidFilledButton("Экспорт Word за выбранный период");
            exportWord.HorizontalAlignment = HorizontalAlignment.Stretch;
            exportWord.Click += async (s, e) => await ExportHistoryToWordAsync();
            settingsPanel.Children.Add(exportWord);
            var recordConfig = AndroidOutlinedButton("＋ Настроить запись датчика");
            recordConfig.HorizontalAlignment = HorizontalAlignment.Stretch;
            recordConfig.Click += async (s, e) => {
                var choices = GetHistorySensorChoices();
                if (choices.Count == 0) { StatusText.Text = "Дождитесь числовых данных MQTT."; return; }
                var selected = await ShowHistoryWidgetChoiceDialogAsync("Выбери датчик", choices);
                if (selected == null) return;
                var existing = _historyStore.GraphConfigs().FirstOrDefault(config =>
                    config.DeviceId == HistoryDeviceKey(selected.Item1.Id) && config.WidgetId == selected.Item2.Id);
                var mode = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
                AddChoice(mode, "При изменении + по интервалу", "change_interval");
                AddChoice(mode, "При изменении значения", "change");
                string initialMode = existing != null &&
                    (existing.Mode == "change" || existing.Mode == "change_interval")
                    ? existing.Mode : "change_interval";
                SelectChoice(mode, initialMode);
                var interval = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
                AddChoice(interval, "1 мин", 60000L); AddChoice(interval, "5 мин", 300000L);
                AddChoice(interval, "15 мин", 900000L); AddChoice(interval, "30 мин", 1800000L);
                AddChoice(interval, "1 час", 3600000L); AddChoice(interval, "2 часа", 7200000L);
                AddChoice(interval, "6 часов", 21600000L); AddChoice(interval, "12 часов", 43200000L);
                long initialInterval = existing == null ? 1800000L : existing.IntervalMs;
                long[] supportedIntervals = { 60000L, 300000L, 900000L, 1800000L, 3600000L, 7200000L, 21600000L, 43200000L };
                if (!supportedIntervals.Contains(initialInterval)) initialInterval = 1800000L;
                SelectChoice(interval, initialInterval);
                mode.SelectionChanged += (modeSender, modeArgs) =>
                {
                    var currentMode = mode.SelectedItem as ComboBoxItem;
                    interval.IsEnabled = currentMode == null || !String.Equals(Convert.ToString(currentMode.Tag), "change", StringComparison.Ordinal);
                };
                var currentModeItem = mode.SelectedItem as ComboBoxItem;
                interval.IsEnabled = currentModeItem == null || !String.Equals(Convert.ToString(currentModeItem.Tag), "change", StringComparison.Ordinal);
                var panel = new StackPanel();
                panel.Children.Add(new TextBlock {
                    Text = String.IsNullOrWhiteSpace(selected.Item2.Title) ? selected.Item2.Id : selected.Item2.Title,
                    FontSize = AndroidDp.ToSp(15, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:15", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap
                });
                panel.Children.Add(new TextBlock {
                    Text = "Устройство: " + (String.IsNullOrWhiteSpace(selected.Item1.Name) ? selected.Item1.Id : selected.Item1.Name),
                    FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12", Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)),
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 6)
                });
                panel.Children.Add(new TextBlock {
                    Text = "Режим записи", FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178))
                });
                panel.Children.Add(mode);
                panel.Children.Add(new TextBlock {
                    Text = "Интервал для периодической записи", FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)),
                    Margin = new Thickness(0, 6, 0, 0)
                });
                panel.Children.Add(interval);
                var form = new Border {
                    Padding = new Thickness(20, 8, 20, 4),
                    Child = panel
                };
                var dialog = new ContentDialog {
                    Title = existing == null ? "Добавить запись датчика" : "Настроить запись датчика",
                    Content = form, PrimaryButtonText = "Сохранить", SecondaryButtonText = "Отмена"
                };
                if (await ShowAndroidDialogAsync(dialog) != ContentDialogResult.Primary) return;
                var selectedMode = mode.SelectedItem as ComboBoxItem;
                var selectedInterval = interval.SelectedItem as ComboBoxItem;
                if (selectedMode == null || selectedInterval == null) return;
                _historyStore.AddGraphConfig(new HistoryGraphConfig {
                    DeviceId = selected.Item1.Id, WidgetId = selected.Item2.Id,
                    Mode = Convert.ToString(selectedMode.Tag),
                    IntervalMs = Convert.ToInt64(selectedInterval.Tag)
                });
                ShowHistory();
            };
            settingsPanel.Children.Add(recordConfig);
            var configuredGraphConfigs = _historyStore.GraphConfigs().Where(config => {
                var device = _dashboardSnapshot.Devices.FirstOrDefault(x => HistoryDeviceKey(x.Id) == config.DeviceId);
                var widget = device == null ? null : device.Widgets.FirstOrDefault(x => x.Id == config.WidgetId);
                return IsHistorySensorWidget(widget);
            }).ToList();
            if (configuredGraphConfigs.Count > 0)
            {
                settingsPanel.Children.Add(new TextBlock {
                    Text = "Настройки записи датчиков",
                    FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    Margin = new Thickness(0, 8, 0, 2)
                });
                foreach (var config in configuredGraphConfigs)
                {
                    var device = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == config.DeviceId);
                    var widget = device == null ? null : device.Widgets.FirstOrDefault(x => x.Id == config.WidgetId);
                    string widgetName = widget == null || String.IsNullOrWhiteSpace(widget.Title)
                        ? config.WidgetId : widget.Title;
                    string recordingSummary;
                    if (String.Equals(config.Mode, "change", StringComparison.Ordinal))
                        recordingSummary = "при изменении";
                    else
                    {
                        long intervalMs = Math.Max(60000L, config.IntervalMs);
                        recordingSummary = "каждые " + (intervalMs >= 3600000L && intervalMs % 3600000L == 0
                            ? (intervalMs / 3600000L) + " ч"
                            : Math.Max(1L, intervalMs / 60000L) + " мин");
                    }
                    settingsPanel.Children.Add(new TextBlock {
                        Text = "• " + widgetName + " — " + recordingSummary,
                        FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)),
                        TextWrapping = TextWrapping.Wrap,
                        Margin = new Thickness(0, 2, 0, 2)
                    });
                }
            }
            var clearHistory = AndroidOutlinedButton("Очистить историю");
            clearHistory.HorizontalAlignment = HorizontalAlignment.Stretch;
            clearHistory.Click += async (s, e) => {
                var dialog = new ContentDialog { Content = "Удалить сохранённую историю измерений?", PrimaryButtonText = "Удалить", SecondaryButtonText = "Отмена" };
                if (await ShowAndroidDialogAsync(dialog) == ContentDialogResult.Primary) { await _historyStore.ClearAsync(); ShowHistory(); }
            };
            settingsPanel.Children.Add(clearHistory);
            root.Children.Add(settingsPanel);
            DashboardHost.Children.Add(root);
            ApplyTextScaleToTree(root);
            _historyCompositeRefreshTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            _historyCompositeRefreshTimer.Tick += HistoryCompositeRefreshTimer_Tick;
            _historyCompositeRefreshTimer.Start();
        }

        private async void HistoryCompositeRefreshTimer_Tick(object sender, object e)
        {
            if (_historyCompositeRefreshRunning) return;
            _historyCompositeRefreshRunning = true;
            try
            {
                if (PageTitle.Text != "История")
                {
                    if (_historyCompositeRefreshTimer != null) _historyCompositeRefreshTimer.Stop();
                    return;
                }
                if (_historyInventoryWasEmpty && _dashboardSnapshot.Devices.Count > 0)
                {
                    _historyInventoryWasEmpty = false;
                    ShowHistory();
                    return;
                }
                string inventoryFingerprint = BuildHistoryInventoryFingerprint();
                if (!String.Equals(inventoryFingerprint, _historyInventoryFingerprint, StringComparison.Ordinal))
                {
                    _historyInventoryFingerprint = inventoryFingerprint;
                    ShowHistory();
                    return;
                }
                foreach (var refresh in _historyCompositeRefreshCallbacks.ToList())
                {
                    try { await refresh(); }
                    catch (Exception ex) { MarfaCoreDiagnostics.Log("History chart refresh failed: " + ex.Message); }
                }
            }
            finally { _historyCompositeRefreshRunning = false; }
        }

        private async Task ExportHistoryToWordAsync()
        {
            try
            {
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long since = _historyStore.DisplaySince();
                var points = await _historyStore.LoadRangeAsync(since, now);
                if (points.Count == 0)
                {
                    await ShowAndroidDialogAsync(new ContentDialog {
                        Title = "Экспорт Word",
                        Content = "За выбранный период пока нет данных.",
                        SecondaryButtonText = "Закрыть"
                    });
                    return;
                }

                var picker = new Windows.Storage.Pickers.FileSavePicker();
                picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.Downloads;
                picker.FileTypeChoices.Add("Документ Word", new List<string> { ".docx" });
                picker.SuggestedFileName = "history_" + DateTime.Now.ToString("yyyyMMdd-HHmm");
                var file = await picker.PickSaveFileAsync();
                if (file == null) return;

                using (var stream = await file.OpenStreamForWriteAsync())
                {
                    stream.SetLength(0);
                    using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
                    {
                        WriteDocxEntry(archive, "[Content_Types].xml",
                            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                            "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                            "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                            "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>" +
                            "</Types>");
                        WriteDocxEntry(archive, "_rels/.rels",
                            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/>" +
                            "</Relationships>");
                        WriteDocxEntry(archive, "word/_rels/document.xml.rels",
                            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>");

                        var body = new StringBuilder();
                        body.Append(DocxParagraph("ESP32 AI Control — история измерений"));
                        body.Append(DocxParagraph("Период: " +
                            (since > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(since).ToLocalTime().ToString("dd.MM.yyyy HH:mm") : "вся сохранённая история") +
                            " — " + DateTimeOffset.FromUnixTimeMilliseconds(now).ToLocalTime().ToString("dd.MM.yyyy HH:mm")));
                        body.Append(DocxParagraph("Измерений: " + points.Count.ToString(CultureInfo.InvariantCulture)));

                        var groups = points.GroupBy(point => Tuple.Create(point.DeviceId, point.WidgetId))
                            .OrderBy(group => group.Key.Item1 + "/" + group.Key.Item2);
                        foreach (var group in groups)
                        {
                            var device = _dashboardSnapshot.Devices.FirstOrDefault(item => item.Id == group.Key.Item1);
                            var widget = device == null ? null : device.Widgets.FirstOrDefault(item => item.Id == group.Key.Item2);
                            string deviceName = device == null || String.IsNullOrWhiteSpace(device.Name) ? group.Key.Item1 : device.Name;
                            string widgetName = widget == null || String.IsNullOrWhiteSpace(widget.Title) ? group.Key.Item2 : widget.Title;
                            string unit = widget == null ? "" : widget.Unit ?? "";
                            body.Append(DocxParagraph("Устройство: " + deviceName));
                            body.Append(DocxParagraph("Элемент: " + widgetName));
                            var rows = new List<List<string>> { new List<string> { "Время", "Значение", "Единица" } };
                            foreach (var point in group.OrderBy(point => point.Timestamp))
                                rows.Add(new List<string> {
                                    DateTimeOffset.FromUnixTimeMilliseconds(point.Timestamp).ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss"),
                                    point.RawValue ?? point.Value.ToString("0.###", CultureInfo.InvariantCulture),
                                    unit
                                });
                            body.Append(DocxTable(rows));
                            body.Append(DocxParagraph(" "));
                        }
                        string document = "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                            "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>" +
                            body +
                            "<w:sectPr><w:pgSz w:w=\"11906\" w:h=\"16838\"/><w:pgMar w:top=\"1134\" w:right=\"1134\" w:bottom=\"1134\" w:left=\"1134\"/></w:sectPr>" +
                            "</w:body></w:document>";
                        WriteDocxEntry(archive, "word/document.xml", document);
                    }
                }
                await ShowAndroidDialogAsync(new ContentDialog {
                    Title = "Экспорт готов",
                    Content = "Измерений: " + points.Count + "\\nФайл: " + file.Name,
                    SecondaryButtonText = "Закрыть"
                });
            }
            catch (Exception ex)
            {
                await ShowAndroidDialogAsync(new ContentDialog {
                    Title = "Ошибка экспорта Word",
                    Content = ex.Message,
                    SecondaryButtonText = "Закрыть"
                });
            }
        }

        private static void WriteDocxEntry(ZipArchive archive, string name, string content)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using (var output = entry.Open())
            using (var writer = new StreamWriter(output, new UTF8Encoding(false)))
                writer.Write(content);
        }

        private static string DocxParagraph(string value)
        {
            return "<w:p><w:r><w:t xml:space=\"preserve\">" + DocxEscape(value) +
                "</w:t></w:r></w:p>";
        }

        private static string DocxTable(IList<List<string>> rows)
        {
            var xml = new StringBuilder();
            xml.Append("<w:tbl><w:tblPr><w:tblBorders>" +
                "<w:top w:val=\"single\" w:sz=\"4\"/><w:left w:val=\"single\" w:sz=\"4\"/>" +
                "<w:bottom w:val=\"single\" w:sz=\"4\"/><w:right w:val=\"single\" w:sz=\"4\"/>" +
                "<w:insideH w:val=\"single\" w:sz=\"4\"/><w:insideV w:val=\"single\" w:sz=\"4\"/>" +
                "</w:tblBorders></w:tblPr>");
            foreach (var row in rows)
            {
                xml.Append("<w:tr>");
                foreach (var cell in row)
                {
                    xml.Append("<w:tc><w:p><w:r>");
                    if (Object.ReferenceEquals(row, rows[0])) xml.Append("<w:rPr><w:b/></w:rPr>");
                    xml.Append("<w:t xml:space=\"preserve\">").Append(DocxEscape(cell)).Append("</w:t>");
                    xml.Append("</w:r></w:p></w:tc>");
                }
                xml.Append("</w:tr>");
            }
            xml.Append("</w:tbl>");
            return xml.ToString();
        }

        private static string DocxEscape(string value)
        {
            return (value ?? "").Replace("&", "&amp;").Replace("<", "&lt;")
                .Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
        }

        private static string EscapeCsv(string value)
        {
            string text = value ?? "";
            return "\"" + text.Replace("\"", "\"\"") + "\"";
        }

        private static void AddChoice(ComboBox picker, string label, object value)
        {
            picker.Items.Add(new ComboBoxItem { Content = label, Tag = value });
        }

        private static void SelectChoice(ComboBox picker, object value)
        {
            foreach (var entry in picker.Items.OfType<ComboBoxItem>())
                if (Convert.ToString(entry.Tag) == Convert.ToString(value)) { picker.SelectedItem = entry; return; }
        }

        private void Pending_Click(object sender, RoutedEventArgs e)
        {
            SetSection("Отложенные", "Отложенные команды", "Запланируйте действие устройства на более позднее время.");
            UpdateNavigation(PendingNav);
            ShowPendingCommands();
        }

        private void ShowPendingCommands()
        {
            if (!_pendingCommandUiTimerHooked)
            {
                _pendingCommandUiTimer.Tick += (sender, args) =>
                {
                    if (PageTitle.Text != "Отложенные") { _pendingCommandUiTimer.Stop(); return; }
                    var currentRoot = DashboardHost.Children.OfType<StackPanel>().FirstOrDefault();
                    var currentList = currentRoot == null ? null : currentRoot.Children.OfType<StackPanel>().LastOrDefault();
                    if (currentList != null) RefreshPendingCommandList(currentList);
                };
                _pendingCommandUiTimerHooked = true;
            }
            _pendingCommandUiTimer.Start();
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();
            // Match Android pageContent: the host already supplies the 10dp top inset.
            var root = new StackPanel { Margin = new Thickness(0) };
            root.Children.Add(new TextBlock {
                Text = "Отложенные голосовые команды",
                FontSize = AndroidDp.ToSp(22, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:22",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244))
            });
            root.Children.Add(new TextBlock {
                Text = "Здесь отображаются команды, которые Марфа уже приняла и ожидает к выполнению.",
                TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)),
                Margin = new Thickness(0, 0, 0, 8)
            });
            // Windows may suspend foreground work; keep this platform limitation visible
            // without wrapping the Android-style page header in a decorative card.
            root.Children.Add(new TextBlock {
                Text = "Отправка выполняется, когда приложение активно и MQTT подключён. Если Windows приостановит приложение, очередь будет обработана после возвращения и восстановления MQTT.",
                TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 144, 202, 249)),
                Margin = new Thickness(0, 0, 0, 8)
            });
            var addButton = AndroidFilledButton("＋ Добавить команду вручную");
            addButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            addButton.Margin = new Thickness(0, 0, 0, 8);
            addButton.Click += async (sender, args) => await ShowAddPendingCommandDialogAsync();
            root.Children.Add(addButton);
            var listPanel = new StackPanel();
            root.Children.Add(listPanel);
            DashboardHost.Children.Add(root);
            ApplyTextScaleToTree(root);
            RefreshPendingCommandList(listPanel);
        }

        private async Task ShowAddPendingCommandDialogAsync()
        {
            var devices = _dashboardSnapshot.Devices.ToList();
            var eligible = devices.SelectMany(device => device.Widgets
                .Where(widget => widget.Type == "TOGGLE" || widget.Type == "BUTTON" || widget.Type == "INPUT")
                .Select(widget => new { Device = device, Widget = widget })).ToList();
            if (eligible.Count == 0)
            {
                await ShowAndroidDialogAsync(new ContentDialog { Title = "Нет доступных элементов",
                    Content = "Не найдены кнопки, переключатели или поля ввода. Подключитесь к MQTT и дождитесь CONFIG.",
                    SecondaryButtonText = "Понятно" });
                return;
            }

            var choices = eligible.Select(x => Tuple.Create(x.Device, x.Widget)).ToList();
            var selectedChoice = choices.FirstOrDefault();
            var choiceButton = AndroidOutlinedButton("");
            choiceButton.HorizontalAlignment = HorizontalAlignment.Stretch;
            Action refreshChoiceLabel = () =>
            {
                if (selectedChoice == null) { choiceButton.Content = "Выбрать элемент"; return; }
                choiceButton.Content = (String.IsNullOrWhiteSpace(selectedChoice.Item2.Title)
                    ? selectedChoice.Item2.Id : selectedChoice.Item2.Title) + "\n" +
                    selectedChoice.Item2.Id + "  •  " +
                    (String.IsNullOrWhiteSpace(selectedChoice.Item1.Name) ? "ESP32" : selectedChoice.Item1.Name);
            };
            refreshChoiceLabel();

            var actionPicker = new ComboBox { Header = "Действие", HorizontalAlignment = HorizontalAlignment.Stretch };
            var valueBox = new TextBox {
                Header = "Значение поля", PlaceholderText = "Введите значение",
                AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap,
                MinHeight = 48, FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility),
                Tag = "AndroidSp:16"
            };
            Action refreshAction = () =>
            {
                actionPicker.Items.Clear();
                var item = selectedChoice == null ? null : eligible.FirstOrDefault(x =>
                    x.Device.Id == selectedChoice.Item1.Id && x.Widget.Id == selectedChoice.Item2.Id);
                valueBox.Visibility = item != null && item.Widget.Type == "INPUT" ? Visibility.Visible : Visibility.Collapsed;
                if (item == null) return;
                if (item.Widget.Type == "BUTTON") actionPicker.Items.Add(new ComboBoxItem { Content = "Нажать", Tag = "1" });
                else if (item.Widget.Type == "INPUT") actionPicker.Items.Add(new ComboBoxItem { Content = "Отправить значение", Tag = "INPUT" });
                else {
                    actionPicker.Items.Add(new ComboBoxItem { Content = "Включить", Tag = "1" });
                    actionPicker.Items.Add(new ComboBoxItem { Content = "Выключить", Tag = "0" });
                }
                actionPicker.SelectedIndex = 0;
            };
            refreshAction();
            choiceButton.Click += async (sender, args) =>
            {
                var selected = await ShowHistoryWidgetChoiceDialogAsync("Выбери элемент", choices);
                if (selected == null) return;
                selectedChoice = selected;
                refreshChoiceLabel();
                refreshAction();
            };

            var modePicker = new ComboBox { Header = "Когда выполнить", HorizontalAlignment = HorizontalAlignment.Stretch };
            modePicker.Items.Add(new ComboBoxItem { Content = "Через промежуток времени", Tag = "relative" });
            modePicker.Items.Add(new ComboBoxItem { Content = "В конкретное время", Tag = "absolute" });
            modePicker.SelectedIndex = 0;
            var delayBox = new TextBox {
                Header = "Через сколько", Text = "10", PlaceholderText = "Например, 10",
                AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap,
                MinHeight = 48, FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility),
                Tag = "AndroidSp:16",
                InputScope = new InputScope { Names = { new InputScopeName { NameValue = InputScopeNameValue.Number } } }
            };
            var unitPicker = new ComboBox { Header = "Единица времени" };
            unitPicker.Items.Add(new ComboBoxItem { Content = "Минут", Tag = 60000L });
            unitPicker.Items.Add(new ComboBoxItem { Content = "Часов", Tag = 3600000L });
            unitPicker.Items.Add(new ComboBoxItem { Content = "Дней", Tag = 86400000L });
            unitPicker.SelectedIndex = 0;
            var scheduledDate = new DatePicker { Header = "Дата выполнения", Date = DateTimeOffset.Now.AddMinutes(10) };
            var scheduledTime = new TimePicker { Header = "Время выполнения", Time = DateTimeOffset.Now.AddMinutes(10).TimeOfDay };
            var relativeTimePanel = new Grid();
            relativeTimePanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            relativeTimePanel.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.4, GridUnitType.Star) });
            delayBox.Margin = new Thickness(0, 0, 8, 0);
            Grid.SetColumn(delayBox, 0);
            Grid.SetColumn(unitPicker, 1);
            relativeTimePanel.Children.Add(delayBox);
            relativeTimePanel.Children.Add(unitPicker);
            var absolutePanel = new StackPanel();
            absolutePanel.Children.Add(scheduledDate);
            absolutePanel.Children.Add(scheduledTime);
            modePicker.SelectionChanged += (sender, args) =>
            {
                bool relative = modePicker.SelectedIndex == 0;
                relativeTimePanel.Visibility = relative ? Visibility.Visible : Visibility.Collapsed;
                absolutePanel.Visibility = relative ? Visibility.Collapsed : Visibility.Visible;
            };
            absolutePanel.Visibility = Visibility.Collapsed;
            var form = new StackPanel();
            form.Children.Add(new TextBlock { Text = "Выбери элемент", FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)) });
            form.Children.Add(choiceButton); form.Children.Add(actionPicker); form.Children.Add(valueBox);
            form.Children.Add(modePicker); form.Children.Add(relativeTimePanel); form.Children.Add(absolutePanel);
            foreach (var child in form.Children) { var element = child as FrameworkElement; if (element != null) element.Margin = new Thickness(0, 0, 0, 8); }
            var dialog = new ContentDialog { Title = "Добавить отложенную команду",
                Content = new ScrollViewer {
                    Content = new Border { Padding = new Thickness(20, 8, 20, 0), Child = form },
                    MaxHeight = 520
                },
                PrimaryButtonText = "Добавить", SecondaryButtonText = "Отмена"};
            dialog.PrimaryButtonClick += (sender, args) =>
            {
                var a = actionPicker.SelectedItem as ComboBoxItem;
                var item = selectedChoice == null ? null : eligible.FirstOrDefault(x =>
                    x.Device.Id == selectedChoice.Item1.Id && x.Widget.Id == selectedChoice.Item2.Id);
                if (item == null || a == null) { args.Cancel = true; StatusText.Text = "Выберите элемент и действие."; return; }
                string value = Convert.ToString(a.Tag);
                if (item.Widget.Type == "INPUT") {
                    value = (valueBox.Text ?? "").Trim();
                    if (value.Length == 0) { args.Cancel = true; valueBox.Header = "Значение поля (обязательно)"; return; }
                }
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long executeAt;
                if (modePicker.SelectedIndex == 0) {
                    long amount; var unit = unitPicker.SelectedItem as ComboBoxItem;
                    if (!Int64.TryParse(delayBox.Text, out amount) || amount <= 0 || unit == null) {
                        args.Cancel = true; delayBox.Header = "Укажите положительный интервал"; return;
                    }
                    long multiplier = Convert.ToInt64(unit.Tag);
                    if (amount > (Int64.MaxValue - now) / multiplier) { args.Cancel = true; delayBox.Header = "Слишком большой интервал"; return; }
                    executeAt = now + amount * multiplier;
                } else {
                    var date = scheduledDate.Date.Date;
                    var local = new DateTime(date.Year, date.Month, date.Day).Add(scheduledTime.Time);
                    executeAt = new DateTimeOffset(local, TimeZoneInfo.Local.GetUtcOffset(local)).ToUnixTimeMilliseconds();
                    if (executeAt <= now) { args.Cancel = true; StatusText.Text = "Выберите время в будущем."; return; }
                }
                bool saved = _delayedCommandStore.Add(new DelayedDeviceCommand {
                    Id = Guid.NewGuid().ToString("N"), DeviceId = item.Device.Id, DeviceName = item.Device.Name,
                    WidgetId = item.Widget.Id, WidgetName = item.Widget.Title, Value = value,
                    CreatedAtUnixMs = now, ExecuteAtUnixMs = executeAt
                });
                if (!saved) { args.Cancel = true; StatusText.Text = "Не удалось сохранить команду. Очередь не изменена."; return; }
                dialog.Hide();
                ShowPendingCommands();
            };
            await ShowAndroidDialogAsync(dialog);
        }

        private void RefreshPendingCommandList(Panel panel)
        {
            panel.Children.Clear();
            IList<DelayedDeviceCommand> commands;
            try { commands = _delayedCommandStore.GetAll().OrderBy(item => item.ExecuteAtUnixMs).ToList(); }
            catch (Exception ex) {
                panel.Children.Add(new TextBlock { Text = "Не удалось прочитать очередь. Запись и отмена заблокированы во избежание потери команд. " + ex.Message,
                    TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 8) });
                return;
            }
            if (commands.Count == 0) {
                panel.Children.Add(new TextBlock {
                    Text = "Сейчас отложенных команд нет.",
                    FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16",
                    Margin = new Thickness(2, 8, 2, 8),
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 176, 176, 176))
                });
                return;
            }
            foreach (var command in commands) {
                var cardContent = new StackPanel();
                var card = new Border {
                    Margin = new Thickness(0, 0, 0, 8),
                    Padding = new Thickness(14, 12, 14, 12),
                    CornerRadius = new CornerRadius(14),
                    BorderThickness = new Thickness(0),
                    Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43)),
                    Child = cardContent
                };
                long remaining = Math.Max(0, command.ExecuteAtUnixMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                string when = DateTimeOffset.FromUnixTimeMilliseconds(command.ExecuteAtUnixMs).ToLocalTime().ToString("dd.MM.yyyy HH:mm");
                string state = command.ExecutionState ?? "";
                bool needsReview = String.Equals(state, "NEEDS_REVIEW", StringComparison.OrdinalIgnoreCase);
                bool dispatching = String.Equals(state, "DISPATCHING", StringComparison.OrdinalIgnoreCase);
                string executionLabel = needsReview
                    ? "Требует проверки: отправка была прервана. Автоматический повтор заблокирован."
                    : dispatching ? "Отправка начата; ожидается подтверждение."
                    : remaining <= 0 ? "Ожидает отправки" : "";
                cardContent.Children.Add(new TextBlock {
                    Text = command.DeviceName + " • " + command.WidgetName + " = " + command.Value,
                    FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18",
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244))
                });
                cardContent.Children.Add(new TextBlock {
                    Text = "Выполнение: " + when,
                    FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 144, 202, 249)),
                    Margin = new Thickness(0, 3, 0, 0)
                });
                cardContent.Children.Add(new TextBlock {
                    Text = FormatPendingRemaining(remaining),
                    FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 129, 199, 132)),
                    Margin = new Thickness(0, 3, 0, 0)
                });
                if (!String.IsNullOrWhiteSpace(executionLabel))
                    cardContent.Children.Add(new TextBlock {
                        Text = executionLabel,
                        FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                        TextWrapping = TextWrapping.Wrap,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 176, 176, 176)),
                        Margin = new Thickness(0, 4, 0, 0)
                    });
                var group = String.IsNullOrWhiteSpace(command.CommandGroupId) ? new List<DelayedDeviceCommand> { command } :
                    commands.Where(item => String.Equals(item.CommandGroupId, command.CommandGroupId, StringComparison.Ordinal)).ToList();
                bool inFlight = group.Any(item => _delayedCommandsInFlight.Contains(item.Id));
                var cancel = AndroidTextButton(inFlight ? "Группа уже выполняется" :
                    group.Count > 1 ? "Отменить оставшиеся части (" + group.Count + ")" : "Удалить");
                cancel.Tag = command.Id;
                cancel.HorizontalAlignment = HorizontalAlignment.Left;
                cancel.IsEnabled = !inFlight;
                cancel.MinWidth = 112;
                cancel.Margin = new Thickness(0, 5, 0, 0);
                cancel.Click += (sender, args) => {
                    string id = Convert.ToString(((Button)sender).Tag);
                    IList<DelayedDeviceCommand> current;
                    try { current = _delayedCommandStore.GetAll(); }
                    catch (Exception ex) { StatusText.Text = "Не удалось прочитать очередь: " + ex.Message; return; }
                    var selected = current.FirstOrDefault(item => String.Equals(item.Id, id, StringComparison.Ordinal));
                    if (selected == null) { RefreshPendingCommandList(panel); return; }
                    var currentGroup = String.IsNullOrWhiteSpace(selected.CommandGroupId) ? new List<DelayedDeviceCommand> { selected } :
                        current.Where(item => String.Equals(item.CommandGroupId, selected.CommandGroupId, StringComparison.Ordinal)).ToList();
                    if (currentGroup.Any(item => _delayedCommandsInFlight.Contains(item.Id))) {
                        StatusText.Text = "Часть этой группы уже отправляется устройству; отменить её нельзя."; return;
                    }
                    bool removed = _delayedCommandStore.RemoveGroup(selected.CommandGroupId, selected.Id);
                    if (!removed)
                    {
                        try
                        {
                            var latest = _delayedCommandStore.GetAll();
                            bool stillPresent = latest.Any(item => String.Equals(item.Id, selected.Id, StringComparison.Ordinal));
                            bool dispatchClaimed = latest.Any(item =>
                                (String.IsNullOrWhiteSpace(selected.CommandGroupId)
                                    ? String.Equals(item.Id, selected.Id, StringComparison.Ordinal)
                                    : String.Equals(item.CommandGroupId, selected.CommandGroupId, StringComparison.Ordinal)) &&
                                String.Equals(item.ExecutionState, "DISPATCHING", StringComparison.OrdinalIgnoreCase));
                            StatusText.Text = dispatchClaimed
                                ? "Отмена невозможна: отправка этой команды уже зафиксирована."
                                : stillPresent ? "Не удалось сохранить отмену. Очередь не изменена."
                                : "Команда уже удалена из очереди.";
                        }
                        catch (Exception ex) { StatusText.Text = "Не удалось проверить результат отмены: " + ex.Message; }
                    }
                    else StatusText.Text = "Отложенная команда отменена.";
                    RefreshPendingCommandList(panel);
                };
                cardContent.Children.Add(cancel);
                panel.Children.Add(card);
            }
            ApplyTextScaleToTree(panel);
        }

        private static string FormatPendingRemaining(long remainingMs)
        {
            long seconds = Math.Max(0, remainingMs) / 1000L;
            long days = seconds / 86400L, hours = (seconds % 86400L) / 3600L;
            long minutes = (seconds % 3600L) / 60L, rest = seconds % 60L;
            if (days > 0) return "через " + days + " д " + hours + " ч";
            if (hours > 0) return "через " + hours + " ч " + minutes + " мин";
            if (minutes > 0) return "через " + minutes + " мин " + rest + " сек";
            return "через " + rest + " сек";
        }

        private void BlockDelayedCommandGroupInSession(DelayedDeviceCommand command)
        {
            if (command == null) return;
            _delayedCommandStore.MarkGroupNeedsReview(command.CommandGroupId, command.Id);
            try
            {
                var group = _delayedCommandStore.GetAll().Where(item =>
                    String.IsNullOrWhiteSpace(command.CommandGroupId)
                        ? String.Equals(item.Id, command.Id, StringComparison.Ordinal)
                        : String.Equals(item.CommandGroupId, command.CommandGroupId, StringComparison.Ordinal));
                foreach (var item in group) _delayedCommandsCompletedButNotRemoved.Add(item.Id);
            }
            catch
            {
                _delayedCommandsCompletedButNotRemoved.Add(command.Id);
            }
        }

        private static bool SameDelayedAction(LocalCommandActionItem left, LocalCommandActionItem right)
        {
            return left != null && right != null &&
                String.Equals(left.DeviceId ?? "", right.DeviceId ?? "", StringComparison.Ordinal) &&
                String.Equals(left.WidgetId ?? "", right.WidgetId ?? "", StringComparison.Ordinal) &&
                ValuesEquivalent(left.Value, right.Value);
        }

        private bool IsDelayedActionSatisfied(LocalCommandActionItem action, IList<MarfaDevice> devices)
        {
            if (action == null) return false;
            var matches = (devices ?? new List<MarfaDevice>())
                .Where(device => String.Equals(device.Id, action.DeviceId, StringComparison.Ordinal))
                .SelectMany(device => (device.Widgets ?? new List<MarfaWidgetState>())
                    .Where(widget => String.Equals(widget.Id, action.WidgetId, StringComparison.Ordinal))
                    .Select(widget => new { Device = device, Widget = widget }))
                .ToList();
            return matches.Count == 1 && matches[0].Device.Online &&
                ValuesEquivalent(matches[0].Widget.Value, action.Value);
        }

        private bool ValidateDelayedScenarioPlan(
            DelayedDeviceCommand command,
            out bool waitingForPriorAction,
            out string reason)
        {
            waitingForPriorAction = false;
            reason = "";
            if (command == null) { reason = "строка очереди отсутствует"; return false; }

            var groupRows = _delayedCommandStore.GetAll().Where(item =>
                String.IsNullOrWhiteSpace(command.CommandGroupId)
                    ? String.Equals(item.Id, command.Id, StringComparison.Ordinal)
                    : String.Equals(item.CommandGroupId, command.CommandGroupId, StringComparison.Ordinal)).ToList();

            // Legacy rows without a plan manifest can still run only when no row
            // in their group carries scenario prerequisites. The prerequisite row
            // itself may have no snapshot while its target row does.
            if (String.IsNullOrWhiteSpace(command.ScenarioRequestedActionsJson) ||
                String.IsNullOrWhiteSpace(command.ScenarioPlannedActionsJson))
            {
                if (groupRows.Any(item => !String.IsNullOrWhiteSpace(item.ScenarioPrerequisitesJson)))
                {
                    reason = "у старой команды с зависимостями отсутствует исходный план сценария";
                    return false;
                }
                return true;
            }

            IList<LocalCommandActionItem> requested;
            IList<LocalCommandActionItem> originalPlan;
            try
            {
                requested = JsonConvert.DeserializeObject<List<LocalCommandActionItem>>(
                    command.ScenarioRequestedActionsJson);
                originalPlan = JsonConvert.DeserializeObject<List<LocalCommandActionItem>>(
                    command.ScenarioPlannedActionsJson);
            }
            catch (Exception ex)
            {
                reason = "не удалось прочитать сохранённый план: " + ex.Message;
                return false;
            }
            if (requested == null || requested.Count == 0 || originalPlan == null || originalPlan.Count == 0)
            {
                reason = "сохранённый план пуст или повреждён";
                return false;
            }

            var liveDevices = BuildMarfaDeviceSnapshot();
            var replanned = IoTScenarioCommandPlanner.Plan(requested, liveDevices, _marfaScenarioStore.GetAll());
            if (!String.IsNullOrWhiteSpace(replanned.BlockedReason))
            {
                reason = "текущая конфигурация сценариев блокирует команду: " + replanned.BlockedReason;
                return false;
            }
            var required = (replanned.Actions ?? new List<LocalCommandActionItem>()).ToList();
            var original = originalPlan.ToList();
            var queued = groupRows.Select(item => new LocalCommandActionItem
            {
                DeviceId = item.DeviceId, WidgetId = item.WidgetId, Value = item.Value
            }).ToList();

            // A changed scenario may introduce a prerequisite that was never
            // approved/scheduled by the user. Never synthesize and send it.
            foreach (var action in required)
            {
                if (!original.Any(old => SameDelayedAction(old, action)))
                {
                    reason = "новый план требует дополнительное действие " +
                        action.DeviceId + "/" + action.WidgetId + "=" + action.Value;
                    return false;
                }
            }

            // Conversely, an obsolete queued action must not be sent just because
            // it was present in the old snapshot.
            foreach (var action in queued)
            {
                if (!required.Any(now => SameDelayedAction(now, action)))
                {
                    reason = "сохранённая часть очереди больше не входит в актуальный план: " +
                        action.DeviceId + "/" + action.WidgetId + "=" + action.Value;
                    return false;
                }
            }

            foreach (var action in required)
            {
                if (queued.Any(item => SameDelayedAction(item, action))) continue;
                if (IsDelayedActionSatisfied(action, liveDevices)) continue;

                // This may be a prerequisite dispatched in the previous timer
                // tick whose MQTT ack arrived before telemetry changed. Give live
                // state the same bounded confirmation window; never send the
                // dependent action while this state remains unknown.
                waitingForPriorAction = true;
                reason = "ожидается подтверждение ранее отправленной части " +
                    action.DeviceId + "/" + action.WidgetId + "=" + action.Value;
                return false;
            }
            return true;
        }

        private async void DelayedCommandTimer_Tick(object sender, object e)
        {
            if (_delayedCommandTickRunning) return;
            int sequenceGeneration = System.Threading.Interlocked.CompareExchange(ref _lifecycleGeneration, 0, 0);
            _delayedCommandTickRunning = true;
            try
            {
                var scheduledScenarios = _scenarioStore.Evaluate(_dashboardSnapshot.Devices, _mqtt.IsConnected);
                if (scheduledScenarios.Count > 0)
                    await ExecuteScenariosAsync(scheduledScenarios, sequenceGeneration);
                var scenarioDeviations = _marfaScenarioMonitor.OnDevicesUpdated(BuildMarfaDeviceSnapshot());
                if (scenarioDeviations.Count > 0)
                    await ExecuteScenarioDeviationsAsync(scenarioDeviations);

                foreach (var command in _delayedCommandStore.GetAll()
                    .Where(x => x.ExecuteAtUnixMs <= DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() &&
                        (String.IsNullOrWhiteSpace(x.ExecutionState) ||
                         String.Equals(x.ExecutionState, "PENDING", StringComparison.OrdinalIgnoreCase)) &&
                        !_delayedCommandsCompletedButNotRemoved.Contains(x.Id)).ToList())
                {
                    if (IsLifecycleSequenceCancelled(sequenceGeneration)) break;
                    // The loop works from a snapshot and may resume after an await.
                    // Re-check persistence and execution state so cancellation or
                    // recovery quarantine cannot leave a stale snapshot executable.
                    var currentCommand = _delayedCommandStore.GetAll().FirstOrDefault(x =>
                        String.Equals(x.Id, command.Id, StringComparison.Ordinal));
                    if (currentCommand == null ||
                        (!String.IsNullOrWhiteSpace(currentCommand.ExecutionState) &&
                         !String.Equals(currentCommand.ExecutionState, "PENDING", StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if (!_mqtt.IsConnected) break;
                    var targetDevice = _dashboardSnapshot.Devices.FirstOrDefault(x => x.Id == command.DeviceId);
                    if (targetDevice == null || !targetDevice.Online) continue;
                    var targetWidget = targetDevice.Widgets.FirstOrDefault(x => x.Id == command.WidgetId);
                    if (targetWidget == null) continue;

                    // Android rebuilds the delayed execution plan from current devices and
                    // scenario definitions. Do the same before each remaining group action.
                    // Already-dispatched prerequisites are accepted only when live telemetry
                    // confirms them; missing/new/obsolete queue rows are never guessed.
                    bool waitingForPriorAction;
                    string replanReason;
                    if (!ValidateDelayedScenarioPlan(command, out waitingForPriorAction, out replanReason))
                    {
                        long overdueMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - command.ExecuteAtUnixMs;
                        if (waitingForPriorAction && overdueMs <= 30000) continue;
                        BlockDelayedCommandGroupInSession(command);
                        StatusText.Text = "Отложенная команда остановлена: " + replanReason +
                            ". Группа заблокирована для проверки, автоматическая отправка оставшихся частей запрещена.";
                        MarfaCoreDiagnostics.Log("MARFA delayed scenario replan blocked group=" +
                            (command.CommandGroupId ?? command.Id) + " reason=" + replanReason);
                        break;
                    }

                    // A delayed logical action must not run merely because its timer expired.
                    // Wait until live ESP32 telemetry confirms every scenario prerequisite.
                    if (!String.IsNullOrWhiteSpace(command.ScenarioPrerequisitesJson))
                    {
                        IList<ScenarioPrerequisite> prerequisites;
                        try { prerequisites = JsonConvert.DeserializeObject<List<ScenarioPrerequisite>>(command.ScenarioPrerequisitesJson); }
                        catch { prerequisites = null; }
                        if (prerequisites == null)
                        {
                            BlockDelayedCommandGroupInSession(command);
                            StatusText.Text = "Отложенная команда остановлена: данные зависимостей повреждены. Группа заблокирована для проверки.";
                            MarfaCoreDiagnostics.Log("MARFA delayed command group quarantined: invalid prerequisite data");
                            break;
                        }
                        var liveDevices = BuildMarfaDeviceSnapshot();
                        bool prerequisitesConfirmed = prerequisites.All(requirement =>
                        {
                            var matches = liveDevices.SelectMany(d => (d.Widgets ?? new List<MarfaWidgetState>())
                                .Where(w => String.Equals(w.Id, requirement.WidgetId, StringComparison.Ordinal))
                                .Select(w => new { Device = d, Widget = w })).ToList();
                            return matches.Count == 1 && matches[0].Device.Online &&
                                String.Equals(matches[0].Device.Id, requirement.DeviceId, StringComparison.Ordinal) &&
                                ValuesEquivalent(matches[0].Widget.Value, requirement.Value);
                        });
                        if (!prerequisitesConfirmed)
                        {
                            if (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - command.ExecuteAtUnixMs > 30000)
                            {
                                BlockDelayedCommandGroupInSession(command);
                                StatusText.Text = "Отложенная команда остановлена: ESP32 не подтвердила подготовку сценария. Группа заблокирована для проверки.";
                                MarfaCoreDiagnostics.Log("MARFA delayed command group quarantined: prerequisite acknowledgement timeout");
                                break;
                            }
                            continue;
                        }
                    }

                    // Claim durably before MQTT. A crash after publish but before
                    // queue removal must never replay this action automatically.
                    if (!_delayedCommandStore.TryMarkDispatching(command.Id))
                    {
                        StatusText.Text = "Не удалось зафиксировать начало отправки. Команда не отправлена.";
                        MarfaCoreDiagnostics.Log("MARFA delayed dispatch claim failed id=" + command.Id);
                        break;
                    }
                    _delayedCommandsInFlight.Add(command.Id);
                    try
                    {
                        string commandId = await _mqtt.SendControlWithIdAsync(command.DeviceId, command.WidgetId, command.Value);
                        if (String.IsNullOrWhiteSpace(commandId))
                        {
                            // PublishAsync can fail while StoreAsync/FlushAsync is in progress;
                            // false therefore does not prove that the broker received nothing.
                            // Quarantine the whole group instead of risking a duplicate publish.
                            BlockDelayedCommandGroupInSession(command);
                            StatusText.Text = "MQTT не подтвердил публикацию «" + command.WidgetName +
                                "». Результат неопределён; повторная отправка группы заблокирована для проверки.";
                            MarfaCoreDiagnostics.Log("MARFA delayed publish result uncertain id=" + command.Id);
                            break;
                        }
                        bool confirmed = await WaitForWidgetCommandConfirmationAsync(command.DeviceId, command.WidgetId, commandId, 5500);
                        if (!confirmed)
                        {
                            BlockDelayedCommandGroupInSession(command);
                            StatusText.Text = "Отложенная команда не подтверждена ESP32: " + command.WidgetName +
                                ". Остаток группы заблокирован для проверки.";
                            MarfaCoreDiagnostics.Log("MARFA delayed command acknowledgement failed; group quarantined id=" + command.Id);
                            break;
                        }
                        if (!_delayedCommandStore.Remove(command.Id))
                        {
                            BlockDelayedCommandGroupInSession(command);
                            StatusText.Text = "Команда могла быть отправлена, но результат не удалось сохранить. Повторная отправка группы заблокирована для проверки.";
                            MarfaCoreDiagnostics.Log("MARFA delayed command removal persistence failed after send id=" + command.Id);
                            break;
                        }
                    }
                    catch (Exception ex)
                    {
                        BlockDelayedCommandGroupInSession(command);
                        StatusText.Text = "Неопределённый результат отправки «" + command.WidgetName +
                            "». Повторная отправка группы заблокирована: " + ex.Message;
                        MarfaCoreDiagnostics.Log("MARFA delayed command outcome uncertain id=" + command.Id + " error=" + ex.Message);
                        break;
                    }
                    finally
                    {
                        _delayedCommandsInFlight.Remove(command.Id);
                    }
                }
                if (PageTitle.Text == "Отложенные")
                {
                    var scroll = DashboardHost.Children.OfType<ScrollViewer>().FirstOrDefault();
                    var root = scroll == null ? null : scroll.Content as StackPanel;
                    var list = root == null ? null : root.Children.OfType<StackPanel>().LastOrDefault();
                    if (list != null) RefreshPendingCommandList(list);
                }
            }
            catch (Exception ex) { StatusText.Text = "Ошибка очереди отложенных команд: " + ex.Message; }
            finally { _delayedCommandTickRunning = false; }
        }

        private void Scenarios_Click(object sender, RoutedEventArgs e)
        {
            SetSection("Сценарии", "Автоматизация", "Условия по датчикам и действия для устройств.");
            ShowScenarios();
        }

        private void ShowScenarios()
        {
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();
            if (_scenarioHubMode == 0)
            {
                ShowMarfaDeviceScenarios();
                return;
            }

            var root = new StackPanel { Margin = new Thickness(0) };
            root.Children.Add(new TextBlock {
                Text = "Сценарии", FontSize = AndroidDp.ToSp(24, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:24",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold
            });
            root.Children.Add(new TextBlock {
                Text = "Автоматизация и правила устройств", FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 188, 182, 200)),
                Margin = new Thickness(0, 2, 0, 12)
            });

            var tabs = CreateScenarioHubTabs(mode => { _scenarioHubMode = mode; ShowScenarios(); });
            tabs.Margin = new Thickness(0, 0, 0, 12);
            root.Children.Add(tabs);

            var top = new Grid { Margin = new Thickness(0, 0, 0, 10) };
            top.ColumnDefinitions.Add(new ColumnDefinition());
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var sectionTitle = new TextBlock {
                Text = "Сценарии", FontSize = AndroidDp.ToSp(22, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:22", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(sectionTitle, 0);
            top.Children.Add(sectionTitle);
            var test = AndroidOutlinedButton("🔔 Тест");
            test.Margin = new Thickness(0, 0, 6, 0);
            test.Click += (s, e) =>
            {
                var sample = _scenarioStore.GetAll().FirstOrDefault();
                string title = sample == null ? "Тест уведомления" : sample.Title;
                string message = sample == null ? "Уведомления работают. Тестовое значение: 25.0°C" :
                    (sample.Message ?? "Условие выполнено: {value}")
                        .Replace("{value}", "25.0")
                        .Replace("{threshold}", sample.Threshold.ToString("0.################", CultureInfo.InvariantCulture))
                        .Replace("{device}", sample.DeviceId ?? "")
                        .Replace("{widget}", sample.WidgetId ?? "");
                try {
                    var xml = ToastNotificationManager.GetTemplateContent(ToastTemplateType.ToastText02);
                    var nodes = xml.GetElementsByTagName("text");
                    nodes.Item(0).AppendChild(xml.CreateTextNode(title));
                    nodes.Item(1).AppendChild(xml.CreateTextNode(message));
                    ToastNotificationManager.CreateToastNotifier().Show(new ToastNotification(xml));
                    StatusText.Text = "Тестовое уведомление отправлено.";
                } catch (Exception ex) { StatusText.Text = "Не удалось показать тестовое уведомление: " + ex.Message; }
            };
            Grid.SetColumn(test, 1);
            test.Margin = new Thickness(0, 0, 4, 0);
            var add = AndroidFilledButton("＋ Добавить");
            add.Click += (s, e) => ShowScenarioEditor(null);
            Grid.SetColumn(add, 2);
            top.Children.Add(test);
            top.Children.Add(add);
            root.Children.Add(top);

            var scenarios = _scenarioStore.GetAll();
            var devices = _dashboardSnapshot.Devices;
            var widgetTitles = devices.SelectMany(d => d.Widgets)
                .GroupBy(w => w.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Title ?? g.Key, StringComparer.Ordinal);
            Func<string, string> widgetName = id => widgetTitles.ContainsKey(id ?? "") ? widgetTitles[id] : "Элемент " + id;
            Func<string, string> deviceName = id => {
                var d = devices.FirstOrDefault(x => x.Id == id);
                return d == null ? "ESP32 " + id : (String.IsNullOrWhiteSpace(d.Name) ? d.Id : d.Name);
            };
            Func<AutomationCondition, string> conditionDescription = condition => {
                string name = widgetName(condition.WidgetId);
                string value = condition.Threshold.ToString("0.################", CultureInfo.InvariantCulture);
                switch ((condition.Operator ?? "").ToUpperInvariant()) {
                    case "ON_FOR_GT": return name + " включён дольше " + value + " мин";
                    case ">": return name + " выше " + value;
                    case ">=": return name + " не ниже " + value;
                    case "<": return name + " ниже " + value;
                    case "<=": return name + " не выше " + value;
                    case "=": case "==": return name + " равен " + value;
                    case "!=": return name + " не равен " + value;
                    default: return name + " " + condition.Operator + " " + value;
                }
            };
            Func<AutomationAction, string> actionDescription = action => {
                string raw = (action.Value ?? "").Trim().ToLowerInvariant();
                string value = raw == "1" || raw == "on" || raw == "true" || raw == "вкл" || raw == "включить"
                    ? "Включить" : raw == "0" || raw == "off" || raw == "false" || raw == "выкл" || raw == "выключить"
                    ? "Выключить" : "Отправить: " + action.Value;
                return deviceName(action.DeviceId) + " · " + widgetName(action.WidgetId) + " — " + value;
            };

            if (scenarios.Count == 0) {
                var empty = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
                empty.Children.Add(new TextBlock { Text = "Пока нет правил", FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18", FontWeight = Windows.UI.Text.FontWeights.SemiBold });
                empty.Children.Add(new TextBlock {
                    Text = "Создайте правило: выберите датчик, задайте условие и действие.",
                    TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 188, 182, 200)),
                    Margin = new Thickness(0, 6, 0, 0)
                });
                root.Children.Add(ScenarioCard(empty, 16, 18, 16, 18));
            }

            foreach (var scenario in scenarios) {
                var body = new StackPanel();
                var heading = new Grid();
                heading.ColumnDefinitions.Add(new ColumnDefinition());
                heading.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                var name = new TextBlock {
                    Text = String.IsNullOrWhiteSpace(scenario.Title) ? "Без названия" : scenario.Title,
                    FontSize = AndroidDp.ToSp(19, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:19", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center
                };
                var dot = new TextBlock {
                    Text = scenario.Enabled ? "●" : "○", FontSize = AndroidDp.ToView(22), Tag = "AndroidDpIcon:22",
                    Foreground = new SolidColorBrush(scenario.Enabled
                        ? Color.FromArgb(255, 129, 201, 149) : Color.FromArgb(255, 188, 182, 200)),
                    VerticalAlignment = VerticalAlignment.Center
                };
                Grid.SetColumn(dot, 1); heading.Children.Add(name); heading.Children.Add(dot);
                body.Children.Add(heading);
                var status = new Border {
                    CornerRadius = new CornerRadius(8),
                    Background = new SolidColorBrush(scenario.Enabled
                        ? Color.FromArgb(255, 32, 59, 45) : Color.FromArgb(255, 57, 54, 64)),
                    Padding = new Thickness(10, 6, 10, 6),
                    Margin = new Thickness(0, 8, 0, 12),
                    HorizontalAlignment = HorizontalAlignment.Left,
                    Child = new TextBlock {
                        Text = scenario.Enabled ? "ПРАВИЛО ВКЛЮЧЕНО" : "ПРАВИЛО ВЫКЛЮЧЕНО",
                        FontSize = AndroidDp.ToSp(11, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:11", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(scenario.Enabled
                            ? Color.FromArgb(255, 155, 224, 174) : Color.FromArgb(255, 208, 201, 213))
                    }
                };
                body.Children.Add(status);

                Action<string, Color, List<string>> addSection = (sectionHeading, accent, lines) => {
                    if (lines == null || lines.Count == 0) return;
                    body.Children.Add(new TextBlock {
                        Text = sectionHeading, FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(accent), Margin = new Thickness(0, 5, 0, 5)
                    });
                    foreach (var line in lines)
                        body.Children.Add(new TextBlock {
                            Text = "•  " + line, FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", TextWrapping = TextWrapping.Wrap,
                            Margin = new Thickness(4, 3, 0, 3)
                        });
                };
                var conditions = (scenario.Conditions ?? new List<AutomationCondition>()).Select((condition, index) =>
                    (index == 0 ? "" : (condition.Connector == "OR" ? "ИЛИ  " : "И  ")) + conditionDescription(condition)).ToList();
                addSection("ЕСЛИ ВЫПОЛНЯЕТСЯ", Color.FromArgb(255, 144, 202, 249), conditions);
                if (!String.IsNullOrWhiteSpace(scenario.Message))
                    addSection("ТЕКСТ УВЕДОМЛЕНИЯ", Color.FromArgb(255, 255, 209, 128), new List<string> { scenario.Message });

                if (scenario.ActionType == "MQTT_CONTROL") {
                    var actions = scenario.Actions ?? new List<AutomationAction>();
                    if (actions.Count == 0 && !String.IsNullOrWhiteSpace(scenario.ActionDeviceId) && !String.IsNullOrWhiteSpace(scenario.ActionWidgetId))
                        actions = new List<AutomationAction> { new AutomationAction {
                            DeviceId = scenario.ActionDeviceId, WidgetId = scenario.ActionWidgetId, Value = scenario.ActionValue
                        }};
                    addSection("ТОГДА ВЫПОЛНИТЬ", Color.FromArgb(255, 128, 203, 196),
                        actions.Count == 0 ? new List<string> { "Действие не настроено" } :
                        actions.Select((action, index) => (index + 1) + ". " + actionDescription(action)).ToList());
                } else {
                    addSection("ТОГДА ВЫПОЛНИТЬ", Color.FromArgb(255, 128, 203, 196), new List<string> { "Показать уведомление" });
                }
                if (scenario.VerifyEnabled) {
                    string op = scenario.VerifyOperator == ">" ? "выше" : scenario.VerifyOperator == ">=" ? "не ниже" :
                        scenario.VerifyOperator == "<" ? "ниже" : scenario.VerifyOperator == "<=" ? "не выше" :
                        scenario.VerifyOperator == "!=" ? "не равно" : "равно";
                    addSection("ПРОВЕРКА РЕЗУЛЬТАТА", Color.FromArgb(255, 206, 147, 216),
                        new List<string> { widgetName(scenario.VerifyWidgetId) + " " + op + " " +
                            scenario.VerifyValue.ToString("0.################", CultureInfo.InvariantCulture) });
                }
                body.Children.Add(new TextBlock {
                    Text = (scenario.NotificationEnabled ? "🔔  Уведомления включены" : "🔔  Уведомления отключены"),
                    FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12", Foreground = new SolidColorBrush(Color.FromArgb(255, 188, 182, 200)),
                    Margin = new Thickness(0, 10, 0, 8)
                });

                var primary = new Grid();
                primary.ColumnDefinitions.Add(new ColumnDefinition());
                primary.ColumnDefinitions.Add(new ColumnDefinition());
                var toggle = AndroidOutlinedButton(scenario.Enabled ? "Выключить" : "Включить");
                toggle.Margin = new Thickness(0, 0, 4, 0);
                toggle.Click += (s, e) => {
                    if (!_scenarioStore.SetEnabled(scenario.Id, !scenario.Enabled)) {
                        StatusText.Text = "Не удалось сохранить состояние сценария. Предыдущие данные сохранены.";
                        return;
                    }
                    if (scenario.Enabled) CancelScenarioVerification(scenario.Id);
                    ShowScenarios();
                };
                var edit = AndroidOutlinedButton("Изменить");
                edit.Margin = new Thickness(4, 0, 0, 0);
                edit.Click += (s, e) => ShowScenarioEditor(_scenarioStore.GetAll().FirstOrDefault(x => x.Id == scenario.Id));
                Grid.SetColumn(edit, 1); primary.Children.Add(toggle); primary.Children.Add(edit);
                body.Children.Add(primary);

                var secondary = new Grid { Margin = new Thickness(0, 6, 0, 0) };
                secondary.ColumnDefinitions.Add(new ColumnDefinition());
                secondary.ColumnDefinitions.Add(new ColumnDefinition());
                var copy = AndroidOutlinedButton("Копировать");
                copy.Margin = new Thickness(0, 0, 4, 0);
                copy.Click += (s, e) => {
                    var source = _scenarioStore.GetAll().FirstOrDefault(x => x.Id == scenario.Id);
                    if (source == null) return;
                    var duplicate = JsonConvert.DeserializeObject<AutomationScenario>(JsonConvert.SerializeObject(source));
                    duplicate.Id = Guid.NewGuid().ToString("N");
                    duplicate.Title = source.Title + " (копия)";
                    duplicate.Enabled = false;
                    if (!_scenarioStore.Save(duplicate)) { StatusText.Text = "Не удалось скопировать сценарий. Предыдущие данные сохранены."; return; }
                    ShowScenarios();
                };
                var remove = AndroidOutlinedButton("Удалить");
                remove.Margin = new Thickness(4, 0, 0, 0);
                remove.Click += async (s, e) => {
                    var confirmation = new ContentDialog {
                        Content = "Удалить правило «" + scenario.Title + "»?",
                        PrimaryButtonText = "Удалить",
                        SecondaryButtonText = "Отмена"};
                    var result = await ShowAndroidDialogAsync(confirmation);
                    if (result != ContentDialogResult.Primary) return;
                    if (!_scenarioStore.Delete(scenario.Id)) {
                        StatusText.Text = "Не удалось удалить сценарий. Предыдущие данные сохранены.";
                        return;
                    }
                    CancelScenarioVerification(scenario.Id);
                    ShowScenarios();
                };
                Grid.SetColumn(remove, 1); secondary.Children.Add(copy); secondary.Children.Add(remove);
                body.Children.Add(secondary);
                root.Children.Add(ScenarioCard(body, 16, 16, 16, 16));
            }
            DashboardHost.Children.Add(root);
            ApplyTextScaleToTree(root);
        }

        private Border ScenarioCard(Panel content, double left, double top, double right, double bottom)
        {
            return new Border {
                Margin = new Thickness(0, 0, 0, 12),
                Padding = new Thickness(left, top, right, bottom),
                CornerRadius = new CornerRadius(14),
                Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43)),
                BorderBrush = new SolidColorBrush(Colors.Transparent),
                BorderThickness = new Thickness(0),
                Child = content
            };
        }

        private void ShowScenarioEditor(AutomationScenario existing)
        {
            var conditionWidgets = _dashboardSnapshot.Devices
                .SelectMany(d => d.Widgets.Where(w => w.Type == "VALUE" || w.Type == "STATUS" || w.Type == "TOGGLE" || w.Type == "BUTTON")
                    .Select(w => new { Device = d, Widget = w }))
                .OrderBy(x => String.IsNullOrWhiteSpace(x.Widget.Page) ? "Основная" : x.Widget.Page, StringComparer.Ordinal)
                .ThenBy(x => x.Widget.Order).ThenBy(x => x.Widget.Title, StringComparer.Ordinal)
                .ThenBy(x => x.Device.Id, StringComparer.Ordinal)
                .GroupBy(x => x.Widget.Id, StringComparer.Ordinal)
                .Select(group => group.First()).ToList();
            var controls = conditionWidgets
                .Where(x => x.Widget.Type == "TOGGLE" || x.Widget.Type == "BUTTON")
                .ToList();
            var editorDialog = new ContentDialog {
                Title = existing == null ? "Новый сценарий" : "Редактирование сценария",
                FullSizeDesired = true,
                SecondaryButtonText = "Закрыть"
            };
            var root = new StackPanel();
            Action<TextBox> styleScenarioField = field => {
                field.Padding = new Thickness(14, 8, 14, 8);
                field.FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility);
                field.Tag = "AndroidSp:16";
                field.MinHeight = Math.Max(field.MinHeight, 48);
                // Give the editable area its own surface so it does not merge
                // visually with the dialog card or the label above it.
                field.Background = new SolidColorBrush(Color.FromArgb(255, 31, 32, 38));
                field.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 104, 98, 118));
                field.BorderThickness = new Thickness(1);
                field.Margin = new Thickness(0, 0, 0, 12);
            };
            Action<ComboBox> styleScenarioPicker = picker => {
                picker.Padding = new Thickness(10, 0, 10, 0);
                picker.Tag = "AndroidCustomPadding";
                picker.MinHeight = Math.Max(picker.MinHeight, 50);
                picker.Background = new SolidColorBrush(Color.FromArgb(255, 31, 32, 38));
                picker.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 104, 98, 118));
                picker.BorderThickness = new Thickness(1);
                picker.Margin = new Thickness(0, 0, 0, 12);
            };
            var title = new TextBox {
                Header = "Название", Text = existing == null ? "Температура высокая" : existing.Title,
                AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap
            };
            var message = new TextBox { Header = "Текст уведомления", Text = existing == null ? "Условие выполнено: {value}" : existing.Message, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 56 };
            var sensorPicker = new ComboBox { Header = "Датчик", HorizontalAlignment = HorizontalAlignment.Stretch };
            foreach (var x in conditionWidgets) sensorPicker.Items.Add(new ComboBoxItem { Content = x.Widget.Title + " (" + x.Device.Name + ")", Tag = x.Widget.Id });
            if (sensorPicker.Items.Count > 0) sensorPicker.SelectedIndex = 0;
            var operatorPicker = new ComboBox { Header = "Оператор" };
            styleScenarioField(title); styleScenarioField(message);
            styleScenarioPicker(sensorPicker); styleScenarioPicker(operatorPicker);
            foreach (var op in new[] { ">", ">=", "<", "<=", "=", "ON_FOR_GT" })
                operatorPicker.Items.Add(new ComboBoxItem { Content = op == "ON_FOR_GT" ? "Включён дольше (мин)" : op, Tag = op });
            operatorPicker.SelectedIndex = 0;
            var threshold = new TextBox { Header = "Порог / длительность (мин)", Text = "25", InputScope = new InputScope { Names = { new InputScopeName { NameValue = InputScopeNameValue.Number } } } };
            var connector = new ComboBox { Header = "Связь со следующим условием" };
            styleScenarioPicker(connector); styleScenarioField(threshold);
            connector.Items.Add(new ComboBoxItem { Content = "И", Tag = "AND" });
            connector.Items.Add(new ComboBoxItem { Content = "ИЛИ", Tag = "OR" });
            connector.SelectedIndex = 0;
            var conditionsPanel = new StackPanel();
            var conditions = new List<AutomationCondition>();
            Action renderConditions = null;
            renderConditions = () =>
            {
                conditionsPanel.Children.Clear();
                foreach (var condition in conditions.ToList())
                {
                    int conditionIndex = conditions.IndexOf(condition);
                    var row = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 6, 0, 6) };
                    var widgetPicker = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
                    styleScenarioPicker(widgetPicker);
                    foreach (var item in conditionWidgets)
                        widgetPicker.Items.Add(new ComboBoxItem { Content = item.Widget.Title + " (" + item.Device.Name + ")", Tag = item.Widget.Id });
                    int widgetIndex = conditionWidgets.FindIndex(x => String.Equals(x.Widget.Id, condition.WidgetId, StringComparison.Ordinal));
                    if (widgetIndex >= 0) widgetPicker.SelectedIndex = widgetIndex;
                    widgetPicker.SelectionChanged += (sender, args) =>
                    {
                        var selectedWidget = widgetPicker.SelectedItem as ComboBoxItem;
                        if (selectedWidget != null) condition.WidgetId = Convert.ToString(selectedWidget.Tag);
                    };
                    var conditionOperator = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
                    styleScenarioPicker(conditionOperator);
                    foreach (var op in new[] { ">", ">=", "<", "<=", "=", "ON_FOR_GT" })
                        conditionOperator.Items.Add(new ComboBoxItem { Content = op == "ON_FOR_GT" ? "Включён дольше (мин)" : op, Tag = op });
                    int operatorIndex = Array.IndexOf(new[] { ">", ">=", "<", "<=", "=", "ON_FOR_GT" }, condition.Operator);
                    conditionOperator.SelectedIndex = operatorIndex < 0 ? 0 : operatorIndex;
                    conditionOperator.SelectionChanged += (sender, args) =>
                    {
                        var selectedOperator = conditionOperator.SelectedItem as ComboBoxItem;
                        if (selectedOperator != null) condition.Operator = Convert.ToString(selectedOperator.Tag);
                    };
                    var conditionThreshold = new TextBox {
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        Header = "Порог / длительность (мин)",
                        Text = condition.Threshold.ToString(CultureInfo.InvariantCulture),
                        InputScope = new InputScope { Names = { new InputScopeName { NameValue = InputScopeNameValue.Number } } }
                    };
                    styleScenarioField(conditionThreshold);
                    conditionThreshold.TextChanged += (sender, args) =>
                    {
                        double parsed;
                        if (Double.TryParse((conditionThreshold.Text ?? "").Replace(',', '.'), NumberStyles.Any,
                            CultureInfo.InvariantCulture, out parsed) && !Double.IsNaN(parsed) && !Double.IsInfinity(parsed))
                            condition.Threshold = parsed;
                    };
                    row.Children.Add(widgetPicker);
                    row.Children.Add(conditionOperator);
                    row.Children.Add(conditionThreshold);
                    if (conditionIndex > 0)
                    {
                        var joinButton = AndroidTextButton(condition.Connector == "OR" ? "ИЛИ" : "И");
                        joinButton.Margin = new Thickness(3, 0, 0, 0);
                        joinButton.Click += (sender, args) =>
                        {
                            condition.Connector = condition.Connector == "OR" ? "AND" : "OR";
                            renderConditions();
                        };
                        row.Children.Add(joinButton);
                    }
                    if (conditionIndex > 0)
                    {
                        var removeCondition = AndroidTextButton("×");
                        removeCondition.Margin = new Thickness(3, 0, 0, 0);
                        removeCondition.Click += (sender, args) =>
                        {
                            conditions.Remove(condition);
                            if (conditions.Count > 0) conditions[0].Connector = "AND";
                            renderConditions();
                        };
                        row.Children.Add(removeCondition);
                    }
                    var moveConditionUp = AndroidTextButton("↑");
                    moveConditionUp.IsEnabled = conditionIndex > 0; moveConditionUp.Margin = new Thickness(2, 0, 0, 0);
                    moveConditionUp.Click += (sender, args) =>
                    {
                        if (conditionIndex <= 0 || conditionIndex >= conditions.Count) return;
                        var temp = conditions[conditionIndex - 1];
                        conditions[conditionIndex - 1] = conditions[conditionIndex];
                        conditions[conditionIndex] = temp;
                        if (conditions.Count > 0) conditions[0].Connector = "AND";
                        renderConditions();
                    };
                    var moveConditionDown = AndroidTextButton("↓");
                    moveConditionDown.IsEnabled = conditionIndex < conditions.Count - 1; moveConditionDown.Margin = new Thickness(2, 0, 0, 0);
                    moveConditionDown.Click += (sender, args) =>
                    {
                        if (conditionIndex < 0 || conditionIndex >= conditions.Count - 1) return;
                        var temp = conditions[conditionIndex + 1];
                        conditions[conditionIndex + 1] = conditions[conditionIndex];
                        conditions[conditionIndex] = temp;
                        if (conditions.Count > 0) conditions[0].Connector = "AND";
                        renderConditions();
                    };
                    row.Children.Add(moveConditionUp);
                    row.Children.Add(moveConditionDown);
                    conditionsPanel.Children.Add(row);
                }
                ApplyTextScaleToTree(conditionsPanel);
            };
            var addCondition = AndroidOutlinedButton("Добавить условие");
            addCondition.Click += (s, e) =>
            {
                var selected = sensorPicker.SelectedItem as ComboBoxItem;
                var op = operatorPicker.SelectedItem as ComboBoxItem;
                string selectedOperator = op == null ? ">" : Convert.ToString(op.Tag);
                var selectedWidget = selected == null ? null : conditionWidgets.FirstOrDefault(x =>
                    String.Equals(x.Widget.Id, Convert.ToString(selected.Tag), StringComparison.Ordinal));
                double value;
                if (selected == null ||
                    !Double.TryParse((threshold.Text ?? "").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out value) ||
                    Double.IsNaN(value) || Double.IsInfinity(value))
                {
                    StatusText.Text = "Выберите датчик и числовой порог.";
                    return;
                }
                bool durationRule = String.Equals(selectedOperator, "ON_FOR_GT", StringComparison.OrdinalIgnoreCase);
                if (durationRule && (selectedWidget == null ||
                    (selectedWidget.Widget.Type != "TOGGLE" && selectedWidget.Widget.Type != "BUTTON")))
                {
                    StatusText.Text = "Для условия длительности выберите переключатель или кнопку.";
                    return;
                }
                if ((durationRule && conditions.Count > 0) ||
                    (!durationRule && conditions.Any(x => String.Equals(x.Operator, "ON_FOR_GT", StringComparison.OrdinalIgnoreCase))))
                {
                    StatusText.Text = "Условие длительности должно быть единственным условием сценария.";
                    return;
                }
                var join = connector.SelectedItem as ComboBoxItem;
                conditions.Add(new AutomationCondition { WidgetId = Convert.ToString(selected.Tag), Operator = selectedOperator, Threshold = value, Connector = conditions.Count == 0 ? "AND" : (join == null ? "AND" : Convert.ToString(join.Tag)) });
                renderConditions();
            };
            var actionType = new ComboBox { Header = "Тип сценария" };
            styleScenarioPicker(actionType);
            actionType.Items.Add(new ComboBoxItem { Content = "Только уведомление", Tag = "NOTIFICATION" });
            actionType.Items.Add(new ComboBoxItem { Content = "Управление MQTT", Tag = "MQTT_CONTROL" });
            SelectChoice(actionType, existing == null ? "NOTIFICATION" : existing.ActionType);
            var controlPicker = new ComboBox { Header = "Элемент управления", HorizontalAlignment = HorizontalAlignment.Stretch };
            styleScenarioPicker(controlPicker);
            foreach (var x in controls) controlPicker.Items.Add(new ComboBoxItem { Content = x.Widget.Title + " (" + x.Device.Name + ")", Tag = x.Device.Id + "|" + x.Widget.Id });
            if (controlPicker.Items.Count > 0) controlPicker.SelectedIndex = 0;
            var actionValue = new TextBox { Header = "Значение действия", Text = "1", InputScope = new InputScope { Names = { new InputScopeName { NameValue = InputScopeNameValue.Number } } } };
            styleScenarioField(actionValue);
            var actionsPanel = new StackPanel();
            var actions = new List<AutomationAction>();
            Action renderActions = null;
            renderActions = () =>
            {
                actionsPanel.Children.Clear();
                foreach (var action in actions.ToList())
                {
                    int actionIndex = actions.IndexOf(action);
                    var row = new StackPanel { Orientation = Orientation.Vertical, Margin = new Thickness(0, 6, 0, 6) };
                    var targetPicker = new ComboBox { HorizontalAlignment = HorizontalAlignment.Stretch };
                    styleScenarioPicker(targetPicker);
                    foreach (var item in controls)
                        targetPicker.Items.Add(new ComboBoxItem { Content = item.Widget.Title + " (" + item.Device.Name + ")", Tag = item.Device.Id + "|" + item.Widget.Id });
                    int targetIndex = controls.FindIndex(x => x.Device.Id == action.DeviceId && x.Widget.Id == action.WidgetId);
                    if (targetIndex >= 0) targetPicker.SelectedIndex = targetIndex;
                    targetPicker.SelectionChanged += (sender, args) =>
                    {
                        var selectedTarget = targetPicker.SelectedItem as ComboBoxItem;
                        if (selectedTarget == null) return;
                        var ids = Convert.ToString(selectedTarget.Tag).Split('|');
                        if (ids.Length == 2) { action.DeviceId = ids[0]; action.WidgetId = ids[1]; }
                    };
                    var valueEditor = new TextBox { HorizontalAlignment = HorizontalAlignment.Stretch, Text = action.Value ?? "1", InputScope = new InputScope { Names = { new InputScopeName { NameValue = InputScopeNameValue.Number } } } };
                    styleScenarioField(valueEditor);
                    valueEditor.TextChanged += (sender, args) => action.Value = valueEditor.Text;
                    row.Children.Add(targetPicker);
                    row.Children.Add(valueEditor);
                    var up = AndroidTextButton("↑");
                    up.IsEnabled = actionIndex > 0; up.Margin = new Thickness(2, 0, 0, 0);
                    up.Click += (sender, args) =>
                    {
                        if (actionIndex <= 0 || actionIndex >= actions.Count) return;
                        var temp = actions[actionIndex - 1]; actions[actionIndex - 1] = actions[actionIndex]; actions[actionIndex] = temp;
                        renderActions();
                    };
                    var copyAction = AndroidOutlinedButton("Копия");
                    copyAction.Margin = new Thickness(2, 0, 0, 0);
                    copyAction.Click += (sender, args) =>
                    {
                        actions.Insert(actionIndex + 1, new AutomationAction {
                            DeviceId = action.DeviceId, WidgetId = action.WidgetId, Value = action.Value
                        });
                        renderActions();
                    };
                    var down = AndroidTextButton("↓");
                    down.IsEnabled = actionIndex < actions.Count - 1; down.Margin = new Thickness(2, 0, 0, 0);
                    down.Click += (sender, args) =>
                    {
                        if (actionIndex < 0 || actionIndex >= actions.Count - 1) return;
                        var temp = actions[actionIndex + 1]; actions[actionIndex + 1] = actions[actionIndex]; actions[actionIndex] = temp;
                        renderActions();
                    };
                    var removeAction = AndroidTextButton("×");
                    removeAction.Margin = new Thickness(2, 0, 0, 0);
                    removeAction.Click += (sender, args) => { actions.Remove(action); renderActions(); };
                    row.Children.Add(up); row.Children.Add(copyAction); row.Children.Add(down); row.Children.Add(removeAction);
                    actionsPanel.Children.Add(row);
                }
                ApplyTextScaleToTree(actionsPanel);
            };
            var addAction = AndroidOutlinedButton("Добавить действие");
            addAction.Click += (s, e) =>
            {
                var selected = controlPicker.SelectedItem as ComboBoxItem;
                if (selected == null || String.IsNullOrWhiteSpace(actionValue.Text)) { StatusText.Text = "Выберите элемент управления и значение."; return; }
                var ids = Convert.ToString(selected.Tag).Split('|');
                if (ids.Length == 2) actions.Add(new AutomationAction { DeviceId = ids[0], WidgetId = ids[1], Value = actionValue.Text.Trim() });
                renderActions();
            };
            if (existing != null)
            {
                conditions.AddRange(existing.Conditions.Select(x => new AutomationCondition { WidgetId = x.WidgetId, Operator = x.Operator, Threshold = x.Threshold, Connector = x.Connector }));
                actions.AddRange(existing.Actions.Select(x => new AutomationAction { DeviceId = x.DeviceId, WidgetId = x.WidgetId, Value = x.Value }));
                renderConditions(); renderActions();
            }
            root.Children.Add(new TextBlock { Text = existing == null ? "Новый сценарий" : "Редактирование сценария", FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18" });
            root.Children.Add(title); root.Children.Add(sensorPicker); root.Children.Add(operatorPicker); root.Children.Add(threshold); root.Children.Add(connector); root.Children.Add(addCondition); root.Children.Add(conditionsPanel);
            root.Children.Add(actionType); root.Children.Add(message); root.Children.Add(controlPicker); root.Children.Add(actionValue); root.Children.Add(addAction); root.Children.Add(actionsPanel);
            var enabled = new CheckBox { Content = "Сценарий включён", IsChecked = existing == null ? true : existing.Enabled };
            var notifications = new CheckBox { Content = "Показывать уведомление", IsChecked = existing == null ? true : existing.NotificationEnabled };
            var verifyEnabled = new CheckBox { Content = "Проверять результат выполнения", IsChecked = existing != null && existing.VerifyEnabled };
            var verifyTarget = new ComboBox { Header = "Контрольный виджет", HorizontalAlignment = HorizontalAlignment.Stretch };
            styleScenarioPicker(verifyTarget);
            foreach (var x in conditionWidgets)
                verifyTarget.Items.Add(new ComboBoxItem { Content = x.Widget.Title + " (" + x.Device.Name + ")", Tag = x.Widget.Id });
            if (verifyTarget.Items.Count > 0) verifyTarget.SelectedIndex = 0;
            if (existing != null && !String.IsNullOrWhiteSpace(existing.VerifyWidgetId))
            {
                int targetIndex = conditionWidgets.FindIndex(x => String.Equals(x.Widget.Id, existing.VerifyWidgetId, StringComparison.Ordinal));
                if (targetIndex >= 0) verifyTarget.SelectedIndex = targetIndex;
            }
            var verifyTimeout = new TextBox { Header = "Максимум секунд (1–300)", Text = existing == null ? "30" : existing.VerifyTimeoutSec.ToString(CultureInfo.InvariantCulture), InputScope = new InputScope { Names = { new InputScopeName { NameValue = InputScopeNameValue.Number } } } };
            styleScenarioField(verifyTimeout);
            var verifyValue = new TextBox { Header = "Ожидаемое значение", Text = existing == null ? "1" : existing.VerifyValue.ToString(CultureInfo.InvariantCulture), InputScope = new InputScope { Names = { new InputScopeName { NameValue = InputScopeNameValue.Number } } } };
            styleScenarioField(verifyValue);
            var verifySuccess = new TextBox {
                Header = "Сообщение при успехе", Text = existing == null ? "Подтверждение получено: {value}" : existing.VerifySuccessMessage,
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 48
            };
            styleScenarioField(verifySuccess);
            var verifyFailure = new TextBox {
                Header = "Сообщение при тайм-ауте", Text = existing == null ? "Подтверждение не получено" : existing.VerifyFailureMessage,
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 48
            };
            styleScenarioField(verifyFailure);
            root.Children.Add(enabled); root.Children.Add(notifications);
            root.Children.Add(verifyEnabled); root.Children.Add(verifyTarget);
            root.Children.Add(verifyTimeout); root.Children.Add(verifyValue);
            root.Children.Add(verifySuccess); root.Children.Add(verifyFailure);
            root.Children.Add(new TextBlock { Text = "Шаблоны: {value}, {threshold}, {device}, {widget}. Проверка завершается при следующем обновлении целевого виджета.", TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13" });
            var save = AndroidFilledButton("Сохранить сценарий");
            save.Margin = new Thickness(0, 10, 0, 0);
            save.Click += (s, e) =>
            {
                if (conditions.Count == 0)
                {
                    StatusText.Text = "Добавьте хотя бы одно условие.";
                    return;
                }
                var durationCondition = conditions.FirstOrDefault(x =>
                    String.Equals(x.Operator, "ON_FOR_GT", StringComparison.OrdinalIgnoreCase));
                if (durationCondition != null)
                {
                    var durationWidget = conditionWidgets.FirstOrDefault(x =>
                        String.Equals(x.Widget.Id, durationCondition.WidgetId, StringComparison.Ordinal));
                    if (conditions.Count != 1 || durationWidget == null ||
                        (durationWidget.Widget.Type != "TOGGLE" && durationWidget.Widget.Type != "BUTTON"))
                    {
                        StatusText.Text = "Условие длительности должно быть единственным и использовать переключатель или кнопку.";
                        return;
                    }
                }
                bool invalidConditionThreshold = conditionsPanel.Children.OfType<StackPanel>().Any(row =>
                {
                    var editor = row.Children.OfType<TextBox>().FirstOrDefault();
                    double parsed;
                    return editor == null ||
                        !Double.TryParse((editor.Text ?? "").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out parsed) ||
                        Double.IsNaN(parsed) || Double.IsInfinity(parsed);
                });
                if (invalidConditionThreshold)
                {
                    StatusText.Text = "Проверьте числовые пороги всех условий.";
                    return;
                }
                var kindItem = actionType.SelectedItem as ComboBoxItem;
                string kind = kindItem == null ? "NOTIFICATION" : Convert.ToString(kindItem.Tag);
                if (kind == "MQTT_CONTROL" && actions.Count == 0) { StatusText.Text = "Добавьте хотя бы одно действие."; return; }
                int verifySeconds;
                double expectedValue;
                var verifyItem = verifyTarget.SelectedItem as ComboBoxItem;
                if (verifyEnabled.IsChecked == true)
                {
                    if (verifyItem == null)
                    {
                        StatusText.Text = "Выберите контрольный виджет.";
                        return;
                    }
                    int parsedTimeout;
                    verifySeconds = Int32.TryParse(verifyTimeout.Text, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedTimeout)
                        ? Math.Max(1, Math.Min(300, parsedTimeout)) : 30;
                    double parsedVerifyValue;
                    expectedValue = Double.TryParse((verifyValue.Text ?? "").Replace(',', '.'), NumberStyles.Any,
                        CultureInfo.InvariantCulture, out parsedVerifyValue) &&
                        !Double.IsNaN(parsedVerifyValue) && !Double.IsInfinity(parsedVerifyValue)
                        ? parsedVerifyValue : 1.0;
                }
                else { verifySeconds = 30; expectedValue = 1.0; }
                var scenario = existing ?? new AutomationScenario();
                scenario.Title = String.IsNullOrWhiteSpace(title.Text) ? "Сценарий" : title.Text.Trim();
                scenario.Message = String.IsNullOrWhiteSpace(message.Text) ? "{value}" : message.Text.Trim();
                scenario.ActionType = kind;
                scenario.Enabled = enabled.IsChecked == true; scenario.NotificationEnabled = notifications.IsChecked == true;
                scenario.VerifyEnabled = verifyEnabled.IsChecked == true;
                scenario.VerifyTimeoutSec = verifySeconds;
                scenario.VerifyWidgetId = scenario.VerifyEnabled ? Convert.ToString(verifyItem.Tag) : "";
                scenario.VerifyDeviceId = "";
                scenario.VerifyOperator = "=";
                scenario.VerifyValue = expectedValue;
                scenario.VerifySuccessMessage = String.IsNullOrWhiteSpace(verifySuccess.Text) ? "Подтверждение получено: {value}" : verifySuccess.Text.Trim();
                scenario.VerifyFailureMessage = String.IsNullOrWhiteSpace(verifyFailure.Text) ? "Подтверждение не получено" : verifyFailure.Text.Trim();
                scenario.Conditions = conditions.Select(x => new AutomationCondition { WidgetId = x.WidgetId, Operator = x.Operator, Threshold = x.Threshold, Connector = x.Connector }).ToList();
                scenario.Actions = actions.Select(x => new AutomationAction { DeviceId = x.DeviceId, WidgetId = x.WidgetId, Value = x.Value }).ToList();
                var legacyCondition = scenario.Conditions.FirstOrDefault();
                scenario.DeviceId = "";
                scenario.WidgetId = legacyCondition == null ? "" : legacyCondition.WidgetId;
                scenario.Operator = legacyCondition == null ? ">" : legacyCondition.Operator;
                scenario.Threshold = legacyCondition == null ? 0.0 : legacyCondition.Threshold;
                var legacyAction = scenario.Actions.FirstOrDefault();
                scenario.ActionDeviceId = legacyAction == null ? "" : legacyAction.DeviceId;
                scenario.ActionWidgetId = legacyAction == null ? "" : legacyAction.WidgetId;
                scenario.ActionValue = legacyAction == null ? "1" : legacyAction.Value;
                if (!_scenarioStore.Save(scenario))
                {
                    StatusText.Text = "Не удалось сохранить сценарий. Предыдущие данные сохранены.";
                    return;
                }
                CancelScenarioVerification(scenario.Id);
                editorDialog.Hide();
                ShowScenarios();
                StatusText.Text = "Сценарий сохранён.";
            };
            var cancel = AndroidOutlinedButton("Назад");
            cancel.Margin = new Thickness(0, 6, 0, 0);
            cancel.Click += (s, e) => { editorDialog.Hide(); ShowScenarios(); };
            root.Children.Add(save); root.Children.Add(cancel);
            var editorScroll = new ScrollViewer {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollMode = ScrollMode.Enabled,
                HorizontalScrollMode = ScrollMode.Disabled,
                Content = root
            };
            editorDialog.Content = new Border {
                Padding = new Thickness(16, 12, 16, 18),
                Child = editorScroll
            };
            ApplyTextScaleToTree(editorDialog.Content as DependencyObject);
            _ = ShowAndroidDialogAsync(editorDialog);
        }

        private void ShowMarfaDeviceScenarios()
        {
            SetSection("Сценарии", "Автоматизация и правила устройств", "");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();

            var root = new StackPanel { Margin = new Thickness(0) };
            var tabs = CreateScenarioHubTabs(mode => { _scenarioHubMode = mode; ShowScenarios(); });
            tabs.Margin = new Thickness(0, 0, 0, 12);
            root.Children.Add(tabs);

            root.Children.Add(new TextBlock {
                Text = "Сценарии ESP32 / IoTManager", FontSize = AndroidDp.ToSp(21, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:21",
                FontWeight = Windows.UI.Text.FontWeights.Bold
            });
            root.Children.Add(new TextBlock {
                Text = "Загрузите экспорт IoTManager в JSON. ESP32 продолжает выполнять свой локальный сценарий.",
                TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 188, 182, 200)),
                Margin = new Thickness(0, 4, 0, 10)
            });

            var contextTitle = new TextBlock {
                Text = "Источник сценария", FontSize = AndroidDp.ToSp(15, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:15",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 4, 0, 4)
            };
            root.Children.Add(contextTitle);

            var title = new TextBox {
                Header = "Название", Text = "",
                AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap,
                MinHeight = 56,
                FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility),
                Padding = new Thickness(12, 4, 12, 4),
                Tag = "AndroidSp:16",
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            var source = new TextBox {
                Header = "Исходный scenario=>", AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap, MinHeight = 110,
                Visibility = Visibility.Collapsed
            };
            var ids = new TextBox {
                Header = "ID датчиков/виджетов", AcceptsReturn = true,
                TextWrapping = TextWrapping.Wrap, MinHeight = 50,
                Visibility = Visibility.Collapsed
            };
            var editingScenario = String.IsNullOrWhiteSpace(_editingMarfaScenarioId) ? null :
                _marfaScenarioStore.GetAll().FirstOrDefault(x => x.Id == _editingMarfaScenarioId);
            if (editingScenario != null) {
                title.Text = editingScenario.Title;
                source.Text = editingScenario.Source;
                ids.Text = String.Join("\n", editingScenario.SensorIds ?? new List<string>());
            }

            var message = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13" };
            var messageCard = new Border {
                Background = new SolidColorBrush(Color.FromArgb(255, 48, 46, 54)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 69, 65, 77)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12), Margin = new Thickness(0, 0, 0, 8),
                Child = message, Visibility = Visibility.Collapsed
            };
            var uploadInfo = new StackPanel();
            var uploadCard = new Border {
                Background = new SolidColorBrush(Color.FromArgb(255, 48, 46, 54)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 69, 65, 77)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(14),
                Padding = new Thickness(12), Margin = new Thickness(0, 8, 0, 0),
                Child = uploadInfo,
                Visibility = String.IsNullOrWhiteSpace(source.Text) ? Visibility.Collapsed : Visibility.Visible
            };
            Action refreshUploadCard = () => {
                uploadInfo.Children.Clear();
                uploadInfo.Children.Add(new TextBlock {
                    Text = "Файл сценария загружен",
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold, FontSize = AndroidDp.ToSp(15, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:15"
                });
                var sensorIds = (ids.Text ?? "").Split(new[] { '\r', '\n', ',', ';', ' ' },
                    StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                uploadInfo.Children.Add(new TextBlock {
                    Text = "Привязка по ID датчиков/виджетов: " + sensorIds.Count,
                    FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", Margin = new Thickness(0, 4, 0, 0)
                });
                uploadInfo.Children.Add(new TextBlock {
                    Text = String.Join(", ", sensorIds.Take(12)) + (sensorIds.Count > 12 ? " …" : ""),
                    FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12", TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 188, 182, 200)),
                    Margin = new Thickness(0, 3, 0, 0)
                });
            };
            if (!String.IsNullOrWhiteSpace(source.Text)) refreshUploadCard();

            var import = AndroidFilledButton("Загрузить JSON с телефона");
            import.Click += async (s, e) => {
                try {
                    var picker = new Windows.Storage.Pickers.FileOpenPicker();
                    picker.SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary;
                    picker.FileTypeFilter.Add(".json");
                    picker.FileTypeFilter.Add(".txt");
                    var file = await picker.PickSingleFileAsync();
                    if (file == null) return;
                    string raw = await Windows.Storage.FileIO.ReadTextAsync(file);
                    var imported = IoTManagerJsonImporter.Parse(file.Name, raw);
                    if (editingScenario != null && !IoTManagerJsonImporter.SameScenarioSource(source.Text, imported.Source)) {
                        await ShowAndroidDialogAsync(new ContentDialog {
                            Title = "Другой сценарий",
                            Content = "Сейчас редактируется другой сценарий. Сначала сохраните его или очистите форму.",
                            SecondaryButtonText = "Понятно"
                        });
                        return;
                    }
                    var matching = editingScenario ?? _marfaScenarioStore.FindBySource(imported.Source);
                    var currentIds = (ids.Text ?? "").Split(new[] { '\r', '\n', ',', ';', ' ' },
                        StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim()).Where(x => x.Length > 0);
                    var mergedIds = (matching == null ? currentIds : (matching.SensorIds ?? new List<string>()).Concat(currentIds))
                        .Concat(imported.SensorIds).Where(x => !String.IsNullOrWhiteSpace(x))
                        .Select(x => x.Trim()).Distinct(StringComparer.Ordinal).ToList();
                    editingScenario = matching;
                    _editingMarfaScenarioId = matching == null ? null : matching.Id;
                    title.Text = String.IsNullOrWhiteSpace(title.Text) ?
                        (matching == null ? imported.Title : matching.Title) : title.Text;
                    source.Text = imported.Source;
                    ids.Text = String.Join("\n", mergedIds);
                    uploadCard.Visibility = Visibility.Visible;
                    refreshUploadCard();
                    var model = IoTScenarioSemanticAnalyzer.Analyze(IoTScenarioParser.Parse(imported.Source));
                    message.Text = "Файл загружен: " + file.Name + "\nID из config: " + imported.SensorIds.Count +
                        "\nПравил после разбора: " + model.Rules.Count;
                    messageCard.Visibility = Visibility.Visible;
                }
                catch (Exception ex) {
                    message.Text = "Ошибка импорта: " + ex.Message;
                    messageCard.Visibility = Visibility.Visible;
                }
            };
            root.Children.Add(import);
            root.Children.Add(uploadCard);
            root.Children.Add(title);
            root.Children.Add(source);
            root.Children.Add(ids);

            var actions = new Grid { Margin = new Thickness(0, 8, 0, 8) };
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.25, GridUnitType.Star) });
            actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.85, GridUnitType.Star) });
            var validate = AndroidOutlinedButton("Проверить");
            validate.Margin = new Thickness(0, 0, 4, 0);
            validate.Click += (s, e) => {
                var model = IoTScenarioSemanticAnalyzer.Analyze(IoTScenarioParser.Parse(source.Text ?? ""));
                message.Text = DeviceScenarioModelFormatter.Summary(model);
                messageCard.Visibility = Visibility.Visible;
            };
            var save = AndroidFilledButton("Сохранить сценарий");
            save.Margin = new Thickness(4, 0, 4, 0);
            save.Click += (s, e) => {
                var sensorIds = (ids.Text ?? "").Split(new[] { '\r', '\n', ',', ';', ' ' },
                    StringSplitOptions.RemoveEmptyEntries).Select(x => x.Trim())
                    .Where(x => x.Length > 0).Distinct(StringComparer.Ordinal).ToList();
                var model = IoTScenarioSemanticAnalyzer.Analyze(IoTScenarioParser.Parse(source.Text ?? ""));
                if (String.IsNullOrWhiteSpace(title.Text) || sensorIds.Count == 0 || !model.Valid) {
                    message.Text = "Нужно название, хотя бы один ID и корректный сценарий.\n" + DeviceScenarioModelFormatter.Summary(model);
                    messageCard.Visibility = Visibility.Visible;
                    return;
                }
                var duplicate = _marfaScenarioStore.FindBySource(source.Text);
                if (duplicate != null && (editingScenario == null || duplicate.Id != editingScenario.Id)) {
                    message.Text = "Такой сценарий уже сохранён: «" + duplicate.Title + "». Откройте его для изменения, чтобы не создавать дубликат.";
                    messageCard.Visibility = Visibility.Visible;
                    return;
                }
                if (!_marfaScenarioStore.Save(new StoredDeviceScenario {
                    Id = editingScenario == null ? Guid.NewGuid().ToString("N") : editingScenario.Id,
                    Title = title.Text.Trim(), Source = source.Text.Trim(), SensorIds = sensorIds,
                    Enabled = editingScenario == null || editingScenario.Enabled
                })) {
                    message.Text = "Не удалось сохранить сценарий на диск. Старые данные сохранены.";
                    messageCard.Visibility = Visibility.Visible;
                    return;
                }
                _editingMarfaScenarioId = null;
                StatusText.Text = "Сценарий сохранён.";
                ShowMarfaDeviceScenarios();
            };
            var clear = AndroidOutlinedButton("Очистить");
            clear.Margin = new Thickness(4, 0, 0, 0);
            clear.Click += (s, e) => {
                title.Text = ""; source.Text = ""; ids.Text = "";
                editingScenario = null; _editingMarfaScenarioId = null;
                uploadInfo.Children.Clear(); uploadCard.Visibility = Visibility.Collapsed;
                message.Text = ""; messageCard.Visibility = Visibility.Collapsed;
            };
            Grid.SetColumn(validate, 0); Grid.SetColumn(save, 1); Grid.SetColumn(clear, 2);
            actions.Children.Add(validate); actions.Children.Add(save); actions.Children.Add(clear);
            root.Children.Add(actions);

            root.Children.Add(messageCard);

            var deviations = _marfaScenarioMonitor.Snapshot();
            if (deviations.Count > 0) {
                root.Children.Add(new TextBlock {
                    Text = "Текущие отклонения", FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18",
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    Margin = new Thickness(0, 10, 0, 4)
                });
                foreach (var deviation in deviations) {
                    var deviationText = new StackPanel();
                    deviationText.Children.Add(new TextBlock { Text = deviation.Message, FontWeight = Windows.UI.Text.FontWeights.SemiBold });
                    deviationText.Children.Add(new TextBlock { Text = "Условие: " + deviation.Condition, FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", TextWrapping = TextWrapping.Wrap });
                    root.Children.Add(new Border {
                        Background = new SolidColorBrush(Color.FromArgb(255, 75, 43, 48)),
                        CornerRadius = new CornerRadius(12), Padding = new Thickness(10),
                        Margin = new Thickness(0, 4, 0, 4), Child = deviationText
                    });
                }
            }

            var saved = _marfaScenarioStore.GetAll();
            var savedHeader = new Grid { Margin = new Thickness(0, 12, 0, 0) };
            savedHeader.ColumnDefinitions.Add(new ColumnDefinition());
            savedHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            savedHeader.Children.Add(new TextBlock {
                Text = "Сохранённые сценарии", FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            });
            var openSaved = AndroidFilledButton("Открыть список");
            openSaved.Click += (s, e) => ShowMarfaSavedScenarios();
            Grid.SetColumn(openSaved, 1); savedHeader.Children.Add(openSaved);
            root.Children.Add(savedHeader);
            root.Children.Add(new TextBlock {
                Text = saved.Count == 0 ? "Пока нет сохранённых сценариев." : "Сохранено: " + saved.Count,
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", Foreground = new SolidColorBrush(Color.FromArgb(255, 188, 182, 200)),
                Margin = new Thickness(0, 4, 0, 0)
            });

            DashboardHost.Children.Add(root);
            ApplyTextScaleToTree(root);
        }

        private void ShowMarfaSavedScenarios()
        {
            var dialog = new ContentDialog {
                Title = "Сохранённые сценарии",
                FullSizeDesired = true,
                SecondaryButtonText = "Закрыть"
            };
            var root = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };
            root.Children.Add(new TextBlock {
                Text = "Управление контролем выполнения и сохранёнными файлами scenario.txt.",
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", Foreground = new SolidColorBrush(Color.FromArgb(255, 188, 182, 200)),
                Margin = new Thickness(0, 0, 0, 8)
            });
            var list = new StackPanel();
            var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
            root.Children.Add(scroll);
            var summary = new TextBlock {
                Text = "",
                FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 176, 176, 176)),
                Margin = new Thickness(0, 8, 0, 0)
            };
            root.Children.Add(summary);
            Action refresh = null;
            refresh = () => {
                list.Children.Clear();
                var items = _marfaScenarioStore.GetAll();
                if (items.Count == 0) {
                    list.Children.Add(new TextBlock {
                        Text = "Сохранённых сценариев пока нет.",
                        HorizontalAlignment = HorizontalAlignment.Center,
                        Margin = new Thickness(0, 28, 0, 0)
                    });
                    return;
                }
                foreach (var item in items) {
                    var body = new StackPanel();
                    body.Children.Add(new TextBlock { Text = item.Title, FontSize = AndroidDp.ToSp(17, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:17", FontWeight = Windows.UI.Text.FontWeights.SemiBold });
                    body.Children.Add(new TextBlock {
                        Text = "ID датчиков/виджетов: " + item.SensorIds.Count,
                        FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 176, 176, 176)),
                        Margin = new Thickness(0, 4, 0, 0)
                    });
                    string preview = String.Join(", ", item.SensorIds.Take(8)) +
                        (item.SensorIds.Count > 8 ? " …" : "");
                    if (!String.IsNullOrWhiteSpace(preview))
                        body.Children.Add(new TextBlock {
                            Text = preview,
                            FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                            TextWrapping = TextWrapping.Wrap,
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 176, 176, 176)),
                            Margin = new Thickness(0, 3, 0, 5)
                        });
                    var stateRow = new Grid { Margin = new Thickness(0, 8, 0, 4) };
                    stateRow.ColumnDefinitions.Add(new ColumnDefinition());
                    stateRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    stateRow.Children.Add(new TextBlock {
                        Text = item.Enabled ? "Контроль включён" : "Контроль выключен",
                        FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                        Foreground = new SolidColorBrush(item.Enabled
                            ? Color.FromArgb(255, 143, 214, 168)
                            : Color.FromArgb(255, 176, 176, 176)),
                        FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    var toggle = new ToggleSwitch { IsOn = item.Enabled, OnContent = "Вкл", OffContent = "Выкл" };
                    toggle.Toggled += (s, e) => {
                        if (!_marfaScenarioStore.SetEnabled(item.Id, toggle.IsOn)) {
                            StatusText.Text = "Не удалось сохранить состояние сценария.";
                            toggle.IsOn = item.Enabled;
                            return;
                        }
                        refresh();
                    };
                    Grid.SetColumn(toggle, 1); stateRow.Children.Add(toggle); body.Children.Add(stateRow);

                    var buttons = new Grid { Margin = new Thickness(0, 6, 0, 0) };
                    buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1.1, GridUnitType.Star) });
                    buttons.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(0.9, GridUnitType.Star) });
                    var open = AndroidFilledButton("Открыть сценарий");
                    open.Margin = new Thickness(0, 0, 4, 0);
                    open.Click += (s, e) => { dialog.Hide(); ShowMarfaScenarioDetails(item.Id); };
                    var remove = AndroidOutlinedButton("Удалить сценарий");
                    remove.Margin = new Thickness(4, 0, 0, 0);
                    remove.Click += async (s, e) => {
                        var confirmation = new ContentDialog {
                            Content = "Удалить сценарий «" + item.Title + "»?",
                            PrimaryButtonText = "Удалить",
                            SecondaryButtonText = "Отмена"};
                        var result = await ShowAndroidDialogAsync(confirmation);
                        if (result != ContentDialogResult.Primary) return;
                        if (!_marfaScenarioStore.Delete(item.Id)) {
                            StatusText.Text = "Не удалось удалить сценарий из хранилища.";
                            return;
                        }
                        refresh();
                    };
                    Grid.SetColumn(remove, 1); buttons.Children.Add(open); buttons.Children.Add(remove);
                    body.Children.Add(buttons);
                    var card = ScenarioCard(body, 14, 14, 14, 14);
                    card.Margin = new Thickness(0, 0, 0, 8);
                    list.Children.Add(card);
                }
                summary.Text = "Сохранено: " + items.Count;
            };
            refresh();
            dialog.Content = root;
            _ = ShowAndroidDialogAsync(dialog);
        }

        private void ShowMarfaScenarioDetails(string scenarioId)
        {
            var item = _marfaScenarioStore.GetAll().FirstOrDefault(x => x.Id == scenarioId);
            if (item == null) { ShowMarfaDeviceScenarios(); return; }

            var dialog = new ContentDialog {
                Title = item.Title,
                FullSizeDesired = true,
                SecondaryButtonText = "Закрыть"
            };
            var root = new StackPanel { Margin = new Thickness(16, 12, 16, 12) };
            root.Children.Add(new TextBlock {
                Text = "ID датчиков/виджетов: " + item.SensorIds.Count + "\n" +
                    String.Join(", ", item.SensorIds.Take(12)) + (item.SensorIds.Count > 12 ? " …" : ""),
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 188, 182, 200))
            });

            var devices = BuildMarfaDeviceSnapshot();
            var model = IoTScenarioSemanticAnalyzer.Analyze(IoTScenarioParser.Parse(item.Source ?? ""));
            var labels = devices.SelectMany(d => d.Widgets ?? new List<MarfaWidgetState>())
                .GroupBy(w => w.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.First().Title ?? g.Key, StringComparer.Ordinal);

            root.Children.Add(new TextBlock {
                Text = "Что будет сделано по конкретной команде", FontSize = AndroidDp.ToSp(19, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:19",
                FontWeight = Windows.UI.Text.FontWeights.Bold,
                Margin = new Thickness(0, 14, 0, 0)
            });
            root.Children.Add(new TextBlock {
                Text = "Проверка только показывает план. Команды на устройство не отправляются.",
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 188, 182, 200)),
                Margin = new Thickness(0, 2, 0, 0)
            });
            var command = new TextBox {
                Header = "Например: «открой форточку через 20 минут»",
                AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 92,
                Margin = new Thickness(0, 8, 0, 0)
            };
            var preview = new TextBlock { TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13" };
            var previewCard = new Border {
                Background = new SolidColorBrush(Color.FromArgb(255, 48, 46, 54)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 69, 65, 77)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12), Margin = new Thickness(0, 8, 0, 0),
                Child = preview, Visibility = Visibility.Collapsed
            };
            var check = AndroidFilledButton("Проверить команду");
            check.Margin = new Thickness(0, 8, 0, 0);
            check.Click += (s, e) => {
                if (String.IsNullOrWhiteSpace(command.Text)) {
                    preview.Text = "Введите команду для проверки.";
                    previewCard.Visibility = Visibility.Visible;
                    return;
                }
                var previewEngine = new MarfaCommandEngine(new StoredScenarioAdvisor(_marfaScenarioStore));
                var parsed = previewEngine.Parse(command.Text, devices);
                if (parsed.Action != LocalCommandAction.CONTROL || parsed.ActionItems == null || parsed.ActionItems.Count == 0) {
                    preview.Text = "Марфа: " + parsed.Reply;
                    previewCard.Visibility = Visibility.Visible;
                    return;
                }
                var plan = IoTScenarioCommandPlanner.Plan(parsed.ActionItems, devices, _marfaScenarioStore.GetAll());
                if (plan.BlockedReason != null) {
                    preview.Text = "НЕ БУДЕТ ВЫПОЛНЕНО:\n" + plan.BlockedReason;
                    previewCard.Visibility = Visibility.Visible;
                    return;
                }
                var lines = new List<string> {
                    "Марфа поняла: " + parsed.Reply,
                    parsed.DelayMs > 0 ? "Выполнение: через " + TimeSpan.FromMilliseconds(parsed.DelayMs).ToString() : "Выполнение: сейчас"
                };
                if (plan.Prerequisites.Count > 0) {
                    lines.Add("СНАЧАЛА — ЗАВИСИМОСТИ:");
                    foreach (var prerequisite in plan.Prerequisites)
                        lines.Add("• " + prerequisite.Reason + " [ID элемента: " + prerequisite.WidgetId + "]");
                }
                lines.Add("ПОРЯДОК ДЕЙСТВИЙ:");
                foreach (var action in plan.Actions) {
                    string label;
                    if (!labels.TryGetValue(action.WidgetId, out label)) label = action.WidgetId;
                    string operation = action.Value == "1" ? "включить" : action.Value == "0" ? "выключить" : "установить";
                    lines.Add("• " + operation + " «" + label + "» = " + action.Value + " [ID элемента: " + action.WidgetId + "]");
                }
                lines.Add("Результат: проверка не отправила команды на устройство.");
                preview.Text = String.Join("\n", lines);
                previewCard.Visibility = Visibility.Visible;
            };
            root.Children.Add(command);
            root.Children.Add(check);
            root.Children.Add(previewCard);

            root.Children.Add(new TextBlock {
                Text = "Действия устройства", FontSize = AndroidDp.ToSp(19, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:19",
                FontWeight = Windows.UI.Text.FontWeights.Bold,
                Margin = new Thickness(0, 18, 0, 6)
            });
            var overview = DeviceScenarioModelFormatter.ActionOverview(model, labels);
            root.Children.Add(new Border {
                Background = new SolidColorBrush(Color.FromArgb(255, 48, 46, 54)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 69, 65, 77)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12),
                Child = new TextBlock {
                    Text = String.IsNullOrWhiteSpace(overview) ?
                        "Для действий не найдено достаточно данных названий виджетов." : overview,
                    TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14"
                }
            });

            root.Children.Add(new TextBlock {
                Text = "Дерево логики устройства", FontSize = AndroidDp.ToSp(19, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:19",
                FontWeight = Windows.UI.Text.FontWeights.Bold,
                Margin = new Thickness(0, 18, 0, 2)
            });
            root.Children.Add(new TextBlock {
                Text = "Дерево построено из сохранённого scenario.txt и показывает ветвления и действия.",
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 188, 182, 200))
            });
            var treeText = new TextBlock {
                Text = DeviceScenarioModelFormatter.Tree(model, labels),
                TextWrapping = TextWrapping.NoWrap,
                FontFamily = new Windows.UI.Xaml.Media.FontFamily("Consolas"),
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13"
            };
            root.Children.Add(new Border {
                Background = new SolidColorBrush(Color.FromArgb(255, 48, 46, 54)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 69, 65, 77)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12),
                Child = new ScrollViewer {
                    Content = treeText, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled
                }
            });

            root.Children.Add(new TextBlock {
                Text = "Сценарий из JSON-файла", FontSize = AndroidDp.ToSp(19, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:19",
                FontWeight = Windows.UI.Text.FontWeights.Bold,
                Margin = new Thickness(0, 18, 0, 6)
            });
            var sourceText = new TextBlock {
                Text = item.Source ?? "", TextWrapping = TextWrapping.NoWrap,
                FontFamily = new Windows.UI.Xaml.Media.FontFamily("Consolas"), FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12"
            };
            root.Children.Add(new Border {
                Background = new SolidColorBrush(Color.FromArgb(255, 48, 46, 54)),
                BorderBrush = new SolidColorBrush(Color.FromArgb(255, 69, 65, 77)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
                Padding = new Thickness(12),
                Child = new ScrollViewer {
                    Content = sourceText, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto, MaxHeight = 260
                }
            });

            var removeScenario = AndroidOutlinedButton("Удалить сценарий");
            removeScenario.Margin = new Thickness(0, 14, 0, 0);
            removeScenario.Click += (s, e) => {
                dialog.Hide();
                if (!_marfaScenarioStore.Delete(item.Id))
                    StatusText.Text = "Не удалось удалить сценарий из хранилища.";
                else
                    StatusText.Text = "Сценарий удалён.";
                ShowMarfaDeviceScenarios();
            };
            root.Children.Add(removeScenario);

            dialog.Content = new ScrollViewer {
                Content = root,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            ApplyTextScaleToTree(root);
            _ = ShowAndroidDialogAsync(dialog);
        }

        private void ShowSectionFailure(string section, Exception exception)
        {
            string details = exception == null ? "Неизвестная ошибка." : exception.GetType().Name + ": " + exception.Message;
            try
            {
                DashboardHost.Children.Clear();
                DashboardHost.Visibility = Visibility.Visible;
                var panel = new StackPanel { Margin = new Thickness(0, 8, 0, 0) };
                panel.Children.Add(new TextBlock
                {
                    Text = "Не удалось открыть раздел «" + section + "». Данные приложения не изменены.",
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16",
                    Margin = new Thickness(0, 0, 0, 8)
                });
                panel.Children.Add(new TextBlock { Text = details, TextWrapping = TextWrapping.Wrap });
                DashboardHost.Children.Add(panel);
                StatusText.Text = "Ошибка открытия раздела: " + details;
            }
            catch
            {
                try { StatusText.Text = "Ошибка открытия раздела «" + section + "»: " + details; }
                catch { }
            }
        }

        private void Voice_Click(object sender, RoutedEventArgs e)
        {
            try { ShowVoiceSettings(); }
            catch (Exception ex) { ShowSectionFailure("Голос", ex); }
        }

        private void ShowVoiceSettings()
        {
            SetSection("Голос", "Настройки голоса", "Голос Марфы: темп, высота, установленный голос и тест произношения.");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();
            object value;
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue("marfa_voice_rate", out value))
                Double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out _marfaSpeechRate);
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue("marfa_voice_pitch", out value))
                Double.TryParse(Convert.ToString(value, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out _marfaSpeechPitch);
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue("marfa_voice_id", out value))
                _marfaVoiceId = Convert.ToString(value) ?? "";
            if (ApplicationData.Current.LocalSettings.Values.TryGetValue("marfa_voice_preset", out value))
                _marfaVoicePreset = Convert.ToString(value) ?? "custom";

            // Android pageContent supplies the 10dp outer inset; match its 24sp title and 14sp subtitle.
            var root = new StackPanel { Margin = new Thickness(0) };
            root.Children.Add(new TextBlock {
                Text = "Голос", FontSize = AndroidDp.ToSp(24, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:24",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244))
            });
            root.Children.Add(new TextBlock {
                Text = "Настройте звучание Марфы. Доступные голоса зависят от установленного в Windows синтезатора речи.",
                TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)),
                Margin = new Thickness(0, 0, 0, 8)
            });
            root.Children.Add(new Border {
                Height = 1,
                Background = new SolidColorBrush(Color.FromArgb(255, 72, 72, 72)),
                Margin = new Thickness(0, 0, 0, 8)
            });
            var voice = new ComboBox { Header = "Голос Windows", HorizontalAlignment = HorizontalAlignment.Stretch };
            var voices = SpeechSynthesizer.AllVoices.OrderBy(v => v.Language.StartsWith("ru", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
                .ThenBy(v => v.DisplayName).ToList();
            foreach (var item in voices)
                voice.Items.Add(new ComboBoxItem { Content = item.DisplayName + " · " + item.Language, Tag = item.Id });
            int selectedVoice = voices.FindIndex(v => v.Id == _marfaVoiceId);
            if (selectedVoice < 0) selectedVoice = voices.FindIndex(v => v.Language.StartsWith("ru", StringComparison.OrdinalIgnoreCase));
            if (selectedVoice >= 0) voice.SelectedIndex = selectedVoice;
            voice.SelectionChanged += (s, args) =>
            {
                var selected = voice.SelectedItem as ComboBoxItem;
                if (selected != null) _marfaVoiceId = Convert.ToString(selected.Tag);
            };
            root.Children.Add(voice);

            root.Children.Add(new TextBlock { Text = "Пресет", FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16", FontWeight = Windows.UI.Text.FontWeights.SemiBold, Margin = new Thickness(0, 14, 0, 6) });
            var presets = new StackPanel { Orientation = Orientation.Vertical, HorizontalAlignment = HorizontalAlignment.Stretch };
            var rate = new Slider { Minimum = 0.75, Maximum = 1.15, StepFrequency = 0.01, Value = Math.Max(0.75, Math.Min(1.15, _marfaSpeechRate)) };
            var pitch = new Slider { Minimum = 0.85, Maximum = 1.25, StepFrequency = 0.01, Value = Math.Max(0.85, Math.Min(1.25, _marfaSpeechPitch)) };
            Action<string, double, double> applyPreset = (id, rateValue, pitchValue) =>
            {
                _marfaVoicePreset = id;
                _marfaSpeechRate = rateValue;
                _marfaSpeechPitch = pitchValue;
                rate.Value = rateValue;
                pitch.Value = pitchValue;
                SaveMarfaVoiceSettings();
            };
            Action<string, string, string, double, double> addPreset =
                (id, title, description, rateValue, pitchValue) =>
            {
                var detail = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Center };
                detail.Children.Add(new TextBlock {
                    Text = title, FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18", Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244)),
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold
                });
                detail.Children.Add(new TextBlock {
                    Text = description, FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12", Foreground = new SolidColorBrush(Color.FromArgb(255, 180, 174, 190))
                });
                var choice = new RadioButton {
                    GroupName = "MarfaVoicePreset",
                    IsChecked = _marfaVoicePreset == id,
                    Content = detail,
                    Tag = id,
                    VerticalAlignment = VerticalAlignment.Center,
                    MinWidth = 0,
                    Padding = new Thickness(0),
                    Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0))
                };
                choice.Checked += (sender, args) => applyPreset(id, rateValue, pitchValue);
                var preview = AndroidTextButton("▶");
                preview.VerticalAlignment = VerticalAlignment.Center;
                preview.Click += async (sender, args) =>
                {
                    applyPreset(id, rateValue, pitchValue);
                    var selectedVoiceItem = voice.SelectedItem as ComboBoxItem;
                    if (selectedVoiceItem != null) _marfaVoiceId = Convert.ToString(selectedVoiceItem.Tag);
                    SaveMarfaVoiceSettings();
                    await SpeakMarfaAsync("Здравствуйте! Я готова помочь.");
                };
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition());
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.Children.Add(choice);
                Grid.SetColumn(preview, 1);
                row.Children.Add(preview);
                presets.Children.Add(new Border {
                    Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43)),
                    CornerRadius = new CornerRadius(10),
                    Padding = new Thickness(12),
                    Margin = new Thickness(0, 0, 0, 5),
                    Child = row
                });
            };
            addPreset("soft", "🌸 Нежный", "Мягкий и спокойный", 0.88, 1.12);
            addPreset("friendly", "😊 Дружелюбный", "Тёплый и естественный", 0.92, 1.05);
            addPreset("natural", "🎧 Естественный", "Нейтральный", 0.98, 1.00);
            addPreset("assistant", "🤖 Ассистент", "Чёткий и спокойный", 0.94, 0.96);
            root.Children.Add(presets);

            var rateLabel = new TextBlock { Text = "Скорость: " + rate.Value.ToString("0.00", CultureInfo.InvariantCulture), FontSize = AndroidDp.ToSp(15, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:15", Margin = new Thickness(0, 12, 0, 0) };
            rate.ValueChanged += (s, args) => { _marfaSpeechRate = args.NewValue; _marfaVoicePreset = "custom"; rateLabel.Text = "Скорость речи: " + args.NewValue.ToString("0.00", CultureInfo.InvariantCulture); };
            root.Children.Add(rateLabel); root.Children.Add(rate);
            var pitchLabel = new TextBlock { Text = "Высота голоса: " + pitch.Value.ToString("0.00", CultureInfo.InvariantCulture), FontSize = AndroidDp.ToSp(15, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:15", Margin = new Thickness(0, 8, 0, 0) };
            pitch.ValueChanged += (s, args) => { _marfaSpeechPitch = args.NewValue; _marfaVoicePreset = "custom"; pitchLabel.Text = "Высота голоса: " + args.NewValue.ToString("0.00", CultureInfo.InvariantCulture); };
            root.Children.Add(pitchLabel); root.Children.Add(pitch);

            var buttons = new Grid { Margin = new Thickness(0, 12, 0, 0) };
            buttons.ColumnDefinitions.Add(new ColumnDefinition());
            buttons.ColumnDefinitions.Add(new ColumnDefinition());
            var save = AndroidFilledButton("Сохранить настройки");
            save.Click += (s, args) =>
            {
                var selected = voice.SelectedItem as ComboBoxItem;
                if (selected != null) _marfaVoiceId = Convert.ToString(selected.Tag);
                _marfaSpeechRate = rate.Value; _marfaSpeechPitch = pitch.Value;
                SaveMarfaVoiceSettings();
                StatusText.Text = "Настройки голоса сохранены.";
            };
            var test = AndroidOutlinedButton("Прослушать Марфу");
            test.Margin = new Thickness(8, 0, 0, 0);
            test.Click += async (s, args) =>
            {
                var selected = voice.SelectedItem as ComboBoxItem;
                if (selected != null) _marfaVoiceId = Convert.ToString(selected.Tag);
                _marfaSpeechRate = rate.Value; _marfaSpeechPitch = pitch.Value;
                SaveMarfaVoiceSettings();
                await SpeakMarfaAsync("Здравствуйте. Я Марфа. Проверка настроек голоса завершена.");
            };
            buttons.Children.Add(save); Grid.SetColumn(test, 1); buttons.Children.Add(test); root.Children.Add(buttons);
            root.Children.Add(new TextBlock {
                Text = voices.Count == 0 ? "Системные голоса не найдены." :
                    "Установлено голосов Windows: " + voices.Count + ". Для русского языка нужен установленный пакет речи ru-RU.",
                TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", Margin = new Thickness(0, 10, 0, 0)
            });

            var diagnosticButton = AndroidFilledButton("🔬 Проверка Марфы");
            diagnosticButton.Margin = new Thickness(0, 10, 0, 0);
            diagnosticButton.Click += (sender, args) => MarfaTest_Click(sender, args);
            root.Children.Add(diagnosticButton);

            root.Children.Add(new TextBlock {
                Text = "Диагностика распознавания и проверка команд находятся в отдельном разделе «Проверка Марфы». Здесь собраны настройки синтеза речи Windows.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)),
                Margin = new Thickness(0, 8, 0, 0)
            });
            DashboardHost.Children.Add(root);
            ApplyTextScaleToTree(root);
        }

        private async Task RunSpeechEngineDiagnosticsAsync(TextBlock output)
        {
            var report = new StringBuilder();
            report.AppendLine("ДИАГНОСТИКА РЕЧЕВОГО ДВИЖКА WINDOWS");
            report.AppendLine("Время: " + DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture));
            report.AppendLine();

            try
            {
                var systemLanguage = SpeechRecognizer.SystemSpeechLanguage;
                report.AppendLine("Системный язык распознавания: " +
                    (systemLanguage == null ? "НЕ УСТАНОВЛЕН (null)" : systemLanguage.LanguageTag));
            }
            catch (Exception ex)
            {
                report.AppendLine("Системный язык распознавания: ошибка чтения — " +
                    ex.GetType().Name + ": " + ex.Message);
            }

            List<string> topicLanguages = new List<string>();
            try
            {
                topicLanguages = SpeechRecognizer.SupportedTopicLanguages
                    .Select(language => language.LanguageTag).OrderBy(tag => tag).ToList();
                report.AppendLine("Языки тематического/диктовочного распознавания: " +
                    (topicLanguages.Count == 0 ? "список пуст" : String.Join(", ", topicLanguages)));
                report.AppendLine("ru-RU в списке Topic: " +
                    (topicLanguages.Any(tag => String.Equals(tag, "ru-RU", StringComparison.OrdinalIgnoreCase)) ? "ДА" : "НЕТ"));
            }
            catch (Exception ex)
            {
                report.AppendLine("Список Topic: ошибка чтения — " +
                    ex.GetType().Name + ": " + ex.Message);
            }

            try
            {
                var grammarLanguages = SpeechRecognizer.SupportedGrammarLanguages
                    .Select(language => language.LanguageTag).OrderBy(tag => tag).ToList();
                report.AppendLine("Языки локальной грамматики: " +
                    (grammarLanguages.Count == 0 ? "список пуст" : String.Join(", ", grammarLanguages)));
                report.AppendLine("ru-RU в списке Grammar: " +
                    (grammarLanguages.Any(tag => String.Equals(tag, "ru-RU", StringComparison.OrdinalIgnoreCase)) ? "ДА" : "НЕТ"));
            }
            catch (Exception ex)
            {
                report.AppendLine("Список Grammar: ошибка чтения — " +
                    ex.GetType().Name + ": " + ex.Message);
            }

            var russianVoices = SpeechSynthesizer.AllVoices
                .Where(voice => voice.Language.StartsWith("ru", StringComparison.OrdinalIgnoreCase))
                .Select(voice => voice.DisplayName + " (" + voice.Language + ")").ToList();
            report.AppendLine("Русские голоса синтеза (это НЕ распознавание): " +
                (russianVoices.Count == 0 ? "не найдены" : String.Join(", ", russianVoices)));
            report.AppendLine();
            report.AppendLine("ПОЭТАПНАЯ ПРОВЕРКА ДВИЖКА (без включения микрофона):");
            await AppendSpeechProbeAsync(report, null, false, "Системный распознаватель");
            await AppendSpeechProbeAsync(report, "ru-RU", false, "Русский распознаватель");
            await AppendSpeechProbeAsync(report, "ru-RU", true, "Русская локальная грамматика");

            report.AppendLine();
            report.AppendLine("Важно: наличие русского голоса синтеза не означает наличие русского распознавания. Эта проверка не запускает запись с микрофона и не меняет настройки телефона.");
            output.Text = report.ToString();
            MarfaCoreDiagnostics.Log("MARFA speech engine diagnostic completed: " +
                report.ToString().Replace(Environment.NewLine, " | "));
        }

        private async Task AppendSpeechProbeAsync(StringBuilder report, string languageTag, bool useLocalGrammar, string title)
        {
            report.AppendLine();
            report.AppendLine(title + ":");
            SpeechRecognizer recognizer = null;
            try
            {
                // Keep constructor and constraint compilation as separate stages:
                // 0x800455BC must not be misreported as a compilation failure.
                recognizer = String.IsNullOrEmpty(languageTag)
                    ? new SpeechRecognizer()
                    : new SpeechRecognizer(new Windows.Globalization.Language(languageTag));
                report.AppendLine("  Создание: УСПЕШНО");
                report.AppendLine("  Фактический язык: " +
                    (recognizer.CurrentLanguage == null ? "не определён" : recognizer.CurrentLanguage.LanguageTag));

                if (useLocalGrammar)
                {
                    recognizer.Constraints.Add(new SpeechRecognitionListConstraint(
                        new[] { "марфа", "включи свет", "выключи свет" }, "marfa_ru_local_diagnostic"));
                }
                else
                {
                    recognizer.Constraints.Add(new SpeechRecognitionTopicConstraint(
                        SpeechRecognitionScenario.Dictation, "marfa_speech_diagnostic"));
                }

                report.AppendLine("  Добавление ограничения: УСПЕШНО");
                var compile = await recognizer.CompileConstraintsAsync();
                report.AppendLine("  Компиляция: " + compile.Status);
                if (compile.Status == SpeechRecognitionResultStatus.Success)
                    report.AppendLine("  Результат: движок принял эту конфигурацию.");
                else
                    report.AppendLine("  Результат: движок не подготовил эту конфигурацию.");
            }
            catch (Exception ex)
            {
                report.AppendLine("  Этап ошибки: " +
                    (recognizer == null ? "создание SpeechRecognizer" : "добавление ограничения/компиляция"));
                report.AppendLine("  Тип: " + ex.GetType().FullName);
                report.AppendLine("  HRESULT: 0x" +
                    unchecked((uint)ex.HResult).ToString("X8", CultureInfo.InvariantCulture));
                report.AppendLine("  Сообщение: " + ex.Message);
            }
            finally
            {
                if (recognizer != null)
                    recognizer.Dispose();
            }
        }

        private void SaveMarfaVoiceSettings()
        {
            ApplicationData.Current.LocalSettings.Values["marfa_voice_rate"] = _marfaSpeechRate;
            ApplicationData.Current.LocalSettings.Values["marfa_voice_pitch"] = _marfaSpeechPitch;
            ApplicationData.Current.LocalSettings.Values["marfa_voice_id"] = _marfaVoiceId ?? "";
            ApplicationData.Current.LocalSettings.Values["marfa_voice_preset"] = _marfaVoicePreset ?? "custom";
        }
        private void Journal_Click(object sender, RoutedEventArgs e)
        {
            try { ShowJournal(); }
            catch (Exception ex) { ShowSectionFailure("Журнал", ex); }
        }

        private void ShowJournal()
        {
            SetSection("Журнал", "Журнал событий", "Диагностика приложения, MQTT и UDP.");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();

            var header = new Grid { Margin = new Thickness(0, 0, 0, 8) };
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var titleColumn = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Center };
            titleColumn.Children.Add(new TextBlock {
                Text = "Основной лог",
                FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold
            });
            titleColumn.Children.Add(new TextBlock {
                Text = "Сохранено: " + _diagnostics.GetAll().Count + " событий",
                FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 176, 176, 176))
            });
            Grid.SetColumn(titleColumn, 0);
            header.Children.Add(titleColumn);

            var clear = AndroidOutlinedButton("Очистить");
            clear.Margin = new Thickness(4, 0, 4, 0);
            clear.Click += async (sender, args) =>
            {
                var dialog = new ContentDialog {
                    Title = "Очистить журнал?",
                    Content = "Все диагностические записи будут удалены.",
                    PrimaryButtonText = "Очистить",
                    SecondaryButtonText = "Отмена"
                };
                if (await ShowAndroidDialogAsync(dialog) == ContentDialogResult.Primary)
                {
                    _diagnostics.Clear();
                    RenderJournalEntries();
                }
            };
            Grid.SetColumn(clear, 1);
            header.Children.Add(clear);

            var copy = AndroidOutlinedButton("Копировать");
            copy.Margin = new Thickness(4, 0, 0, 0);
            copy.Click += (sender, args) =>
            {
                var lines = _diagnostics.GetAll().Select(entry =>
                    entry.Time.ToString("dd.MM.yyyy HH:mm:ss") + " · " + entry.Level + " · " +
                    entry.Source + Environment.NewLine + entry.Message);
                var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                package.SetText(String.Join(Environment.NewLine, lines));
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                StatusText.Text = "Журнал скопирован в буфер обмена.";
            };
            Grid.SetColumn(copy, 2);
            header.Children.Add(copy);

            DashboardHost.Children.Add(header);
            RenderJournalEntries();
        }

        private void RenderJournalEntries()
        {
            if (PageTitle.Text != "Журнал") return;
            var old = DashboardHost.Children.OfType<StackPanel>().FirstOrDefault(x => Convert.ToString(x.Tag) == "journal-list");
            if (old != null) DashboardHost.Children.Remove(old);

            var list = new StackPanel { Tag = "journal-list" };
            var entries = _diagnostics.GetAll();
            var lines = entries.Select(entry =>
                entry.Time.ToString("dd.MM.yyyy HH:mm:ss") + " · " + entry.Level + " · " +
                entry.Source + Environment.NewLine + entry.Message);
            var text = new TextBlock {
                Text = entries.Count == 0 ? "Записей по выбранному журналу нет." : String.Join(Environment.NewLine + Environment.NewLine, lines),
                FontSize = AndroidDp.ToSp(11, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:11",
                FontFamily = new Windows.UI.Xaml.Media.FontFamily("Consolas"),
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244)),
                IsTextSelectionEnabled = true
            };
            list.Children.Add(new Border {
                Height = 1,
                Background = new SolidColorBrush(Color.FromArgb(255, 72, 72, 72)),
                Margin = new Thickness(0, 2, 0, 4)
            });
            var scroll = new ScrollViewer {
                Content = new Border {
                    Background = new SolidColorBrush(Color.FromArgb(255, 32, 32, 32)),
                    Padding = new Thickness(6, 6, 6, 8),
                    Child = text
                },
                Height = 460,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Auto
            };
            list.Children.Add(scroll);
            DashboardHost.Children.Add(list);
            ApplyTextScaleToTree(list);
            StatusText.Text = "Сохранено: " + entries.Count + " событий";
        }

        private void MqttSettings_Click(object sender, RoutedEventArgs e)
        {
            try { ShowMqttSettings(); }
            catch (Exception ex) { ShowSectionFailure("MQTT", ex); }
        }

        private void ShowMqttSettings()
        {
            SetSection("MQTT-брокеры", "Локальная сеть", "Профили подключения и состояние связи с ESP32.");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();

            var panel = new StackPanel { Margin = new Thickness(0) };
            // Android presents background work as a compact settings row.
            // UWP cannot promise a persistent background MQTT socket, so keep
            // the platform limitation as plain explanatory text, not a fake switch/card.
            panel.Children.Add(new TextBlock {
                Text = "Работа в фоне", FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold
            });
            panel.Children.Add(new TextBlock {
                Text = "Windows 10 Mobile приостанавливает UWP-приложение и его сетевые сокеты. MQTT и Марфа восстанавливаются при возвращении в приложение; постоянная работа после закрытия свайпом не поддерживается.",
                TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)),
                Margin = new Thickness(0, 0, 0, 8)
            });
            panel.Children.Add(new Border {
                Height = 1,
                Background = new SolidColorBrush(Color.FromArgb(255, 72, 72, 72)),
                Margin = new Thickness(0, 0, 0, 8)
            });

            var profilesHeader = new TextBlock {
                Text = "Профили MQTT", FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            };
            panel.Children.Add(profilesHeader);
            panel.Children.Add(new TextBlock {
                Text = "Выбери профиль, чтобы сделать его текущим, или открой редактирование. Состояние облачка относится к текущему подключению.",
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 165, 180)),
                Margin = new Thickness(2, 0, 2, 8)
            });

            List<MqttProfileModel> profiles;
            try { profiles = LoadMqttProfiles(); }
            catch (Exception ex) {
                panel.Children.Add(new TextBlock { Text = "Не удалось загрузить профили MQTT: " + ex.Message,
                    TextWrapping = TextWrapping.Wrap });
                DashboardHost.Children.Add(panel);
                return;
            }
            string selectedId = GetSelectedMqttProfileId(profiles);
            var profileList = new StackPanel();
            foreach (var profile in profiles)
            {
                bool selected = String.Equals(profile.Id, selectedId, StringComparison.Ordinal);
                bool active = selected && _mqtt.IsConnected &&
                    String.Equals(ReadMqttSetting(ActiveMqttProfileKey, ""), profile.Id, StringComparison.Ordinal);
                var row = new Grid();
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(28) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(36) });
                var selectedMark = new TextBlock {
                    Text = selected ? "✓" : "",
                    FontSize = AndroidDp.ToView(17), Tag = "AndroidDpIcon:17", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 105, 240, 174)),
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Left
                };
                Grid.SetColumn(selectedMark, 0);
                row.Children.Add(selectedMark);
                var details = new StackPanel { Orientation = Orientation.Vertical, VerticalAlignment = VerticalAlignment.Center };
                details.Children.Add(new TextBlock {
                    Text = profile.Name, FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16",
                    FontWeight = selected ? Windows.UI.Text.FontWeights.SemiBold : Windows.UI.Text.FontWeights.Normal,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 245, 240, 250))
                });
                details.Children.Add(new TextBlock {
                    Text = String.IsNullOrWhiteSpace(profile.Host) ? "Адрес не задан" : profile.Host + ":" + profile.Port,
                    FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12", Foreground = new SolidColorBrush(Color.FromArgb(255, 180, 174, 190))
                });
                Grid.SetColumn(details, 1);
                row.Children.Add(details);
                var status = new TextBlock {
                    Text = "☁",
                    Foreground = new SolidColorBrush(active ? Color.FromArgb(255, 105, 240, 174) :
                        Color.FromArgb(255, 150, 145, 160)),
                    FontSize = AndroidDp.ToView(23), Tag = "AndroidDpIcon:23", VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                };
                Grid.SetColumn(status, 2);
                row.Children.Add(status);
                var rowCard = new Border {
                    Background = selected
                        ? new SolidColorBrush(Color.FromArgb(255, 43, 43, 43))
                        : new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                    CornerRadius = new CornerRadius(selected ? 10 : 0),
                    Padding = new Thickness(12, 10, 12, 10),
                    Child = row,
                    IsTapEnabled = true
                };
                rowCard.Tapped += async (sender, args) =>
                {
                    SaveSelectedMqttProfileId(profile.Id);
                    await ShowMqttProfileEditorAsync(profile.Id);
                };
                profileList.Children.Add(rowCard);
            }
            panel.Children.Add(profileList);

            var profileActions = new Grid { Margin = new Thickness(0, 8, 0, 12) };
            profileActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            profileActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var add = AndroidOutlinedButton("＋ Добавить");
            add.HorizontalAlignment = HorizontalAlignment.Stretch;
            add.Margin = new Thickness(0, 0, 6, 0);
            add.Click += async (sender, args) => await ShowMqttProfileEditorAsync(null);
            var remove = AndroidOutlinedButton("Удалить выбранный");
            remove.HorizontalAlignment = HorizontalAlignment.Stretch;
            Grid.SetColumn(add, 0);
            Grid.SetColumn(remove, 1);
            remove.Click += async (sender, args) =>
            {
                if (profiles.Count <= 1) {
                    await ShowAndroidDialogAsync(new ContentDialog { Title = "Нельзя удалить профиль",
                        Content = "В приложении должен остаться хотя бы один профиль MQTT.", SecondaryButtonText = "Понятно" });
                    return;
                }
                var profile = profiles.FirstOrDefault(item => item.Id == selectedId) ?? profiles[0];
                var confirm = new ContentDialog { Title = "Удалить профиль?",
                    Content = "Профиль «" + profile.Name + "» будет удалён из списка.",
                    PrimaryButtonText = "Удалить", SecondaryButtonText = "Отмена"};
                if (await ShowAndroidDialogAsync(confirm) != ContentDialogResult.Primary) return;
                if (String.Equals(ReadMqttSetting(ActiveMqttProfileKey, ""), profile.Id, StringComparison.Ordinal))
                {
                    _mqtt.Stop();
                    SaveMqttSetting(ActiveMqttProfileKey, "");
                }
                profiles.RemoveAll(item => String.Equals(item.Id, profile.Id, StringComparison.Ordinal));
                SaveMqttProfiles(profiles);
                SaveSelectedMqttProfileId(profiles[0].Id);
                ShowMqttSettings();
            };
            profileActions.Children.Add(add);
            profileActions.Children.Add(remove);
            panel.Children.Add(profileActions);

            panel.Children.Add(new TextBlock { Text = "Режим подключения", FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold, Margin = new Thickness(2, 5, 0, 4) });
            panel.Children.Add(new TextBlock { Text = "В этой версии сетевой модуль UWP поддерживает одно активное MQTT-соединение. Переключение между профилями выполняется выбором профиля и кнопкой подключения; одновременный приём со всех брокеров пока не включён.",
                TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 190, 184, 200)),
                Margin = new Thickness(2, 0, 2, 10) });

            var selectedProfile = profiles.FirstOrDefault(item => item.Id == selectedId) ?? profiles[0];
            string activeProfileId = ReadMqttSetting(ActiveMqttProfileKey, "");
            bool selectedProfileConnected = _mqtt.IsConnected &&
                String.Equals(activeProfileId, selectedProfile.Id, StringComparison.Ordinal);
            var connectionState = new TextBlock {
                Text = selectedProfileConnected ? "●  MQTT: выбранный профиль подключён" :
                    _mqtt.IsConnected ? "◌  MQTT: подключён другой профиль" : "○  MQTT: нет соединения",
                FontSize = AndroidDp.ToSp(15, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:15", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(selectedProfileConnected ? Color.FromArgb(255, 105, 240, 174) :
                    Color.FromArgb(255, 180, 174, 190)),
                Margin = new Thickness(2, 8, 2, 3)
            };
            panel.Children.Add(connectionState);
            panel.Children.Add(new TextBlock {
                Text = "Выбранный профиль: " + selectedProfile.Name + " · " +
                    (String.IsNullOrWhiteSpace(selectedProfile.Host) ? "адрес не задан" : selectedProfile.Host + ":" + selectedProfile.Port),
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 165, 180)),
                Margin = new Thickness(2, 0, 2, 8)
            });

            var connect = AndroidFilledButton("Подключить выбранный профиль");
            connect.HorizontalAlignment = HorizontalAlignment.Stretch; connect.Margin = new Thickness(0, 3, 0, 6);
            connect.Click += async (sender, args) =>
            {
                int portNumber;
                if (String.IsNullOrWhiteSpace(selectedProfile.Host) ||
                    !Int32.TryParse(selectedProfile.Port, out portNumber) || portNumber < 1 || portNumber > 65535 ||
                    String.IsNullOrWhiteSpace(selectedProfile.Prefix))
                {
                    StatusText.Text = "Заполни адрес, корректный порт и MQTT prefix в настройках профиля.";
                    return;
                }
                SaveMqttSetting("host", selectedProfile.Host);
                SaveMqttSetting("port", portNumber.ToString());
                SaveMqttSetting("prefix", selectedProfile.Prefix);
                SaveMqttSetting("username", selectedProfile.Username);
                SaveMqttSetting("password", selectedProfile.Password);
                SaveMqttSetting("tls", selectedProfile.UseTls ? "true" : "false");
                try
                {
                    if (_mqtt.IsConnected) _mqtt.Stop();
                    SaveMqttSetting(ActiveMqttProfileKey, selectedProfile.Id);
                    StatusText.Text = "Подключение к MQTT-профилю «" + selectedProfile.Name + "»…";
                    await _mqtt.StartAsync(new MqttConnectionSettings {
                        Host = selectedProfile.Host, Port = portNumber, Prefix = selectedProfile.Prefix,
                        Username = selectedProfile.Username, Password = selectedProfile.Password, UseTls = selectedProfile.UseTls
                    });
                    SaveMqttSetting(ActiveMqttProfileKey, selectedProfile.Id);
                    SetDeviceSnapshot(_mqtt.GetSnapshot());
                    StatusText.Text = "Подключено к профилю «" + selectedProfile.Name + "».";
                    ShowMqttSettings();
                }
                catch (Exception ex) { StatusText.Text = "Ошибка MQTT: " + ex.Message; }
            };
            var disconnect = AndroidOutlinedButton("Отключить");
            disconnect.Margin = new Thickness(0, 0, 6, 0);
            disconnect.Click += (sender, args) => {
                _mqtt.Stop(); SaveMqttSetting(ActiveMqttProfileKey, "");
                StatusText.Text = "MQTT отключён вручную."; ShowMqttSettings();
            };
            var hello = AndroidOutlinedButton("HELLO");
            hello.IsEnabled = selectedProfileConnected;
            hello.Click += async (sender, args) => {
                bool sent = await _mqtt.SendHelloAsync();
                StatusText.Text = sent ? "HELLO отправлен." : "HELLO не отправлен: нет соединения.";
            };
            var connectionActions = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 8) };
            connectionActions.Children.Add(disconnect);
            connectionActions.Children.Add(hello);
            panel.Children.Add(connect);
            panel.Children.Add(connectionActions);
            DashboardHost.Children.Add(panel);
            ApplyTextScaleToTree(panel);
        }

        private async Task ShowMqttProfileEditorAsync(string profileId)
        {
            List<MqttProfileModel> profiles;
            try { profiles = LoadMqttProfiles(); }
            catch (Exception ex) { StatusText.Text = "Не удалось открыть профили MQTT: " + ex.Message; return; }
            var existing = String.IsNullOrWhiteSpace(profileId) ? null :
                profiles.FirstOrDefault(item => String.Equals(item.Id, profileId, StringComparison.Ordinal));
            var profile = existing == null ? new MqttProfileModel {
                Name = "Брокер " + (profiles.Count + 1), Host = "", Port = "1883", Prefix = "IoTManager"
            } : new MqttProfileModel {
                Id = existing.Id, Name = existing.Name, Host = existing.Host, Port = existing.Port,
                Prefix = existing.Prefix, Username = existing.Username, Password = existing.Password, UseTls = existing.UseTls
            };
            var name = new TextBox { Header = "Название профиля", Text = profile.Name, MaxLength = 64, MinHeight = 54, AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap, FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Padding = new Thickness(12, 0, 12, 0), Tag = "AndroidSp:16" };
            var host = new TextBox { Header = "Адрес брокера", PlaceholderText = "broker.example.com", Text = profile.Host, MaxLength = 512, MinHeight = 54, AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap, FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Padding = new Thickness(12, 0, 12, 0), Tag = "AndroidSp:16" };
            var port = new TextBox { Header = "Порт", Text = profile.Port, MaxLength = 5, MinHeight = 54, AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap, FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Padding = new Thickness(12, 0, 12, 0), Tag = "AndroidSp:16", InputScope = new InputScope { Names = { new InputScopeName { NameValue = InputScopeNameValue.Number } } } };
            var prefix = new TextBox { Header = "MQTT prefix", Text = profile.Prefix, MaxLength = 128, MinHeight = 54, AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap, FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Padding = new Thickness(12, 0, 12, 0), Tag = "AndroidSp:16" };
            var username = new TextBox { Header = "Пользователь", Text = profile.Username, MaxLength = 256, MinHeight = 54, AcceptsReturn = false, TextWrapping = TextWrapping.NoWrap, FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Padding = new Thickness(12, 0, 12, 0), Tag = "AndroidSp:16" };
            var password = new PasswordBox { Header = "Пароль", Password = profile.Password, MaxLength = 512, MinHeight = 54, FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Padding = new Thickness(12, 0, 12, 0), Tag = "AndroidSp:16" };
            var tls = new CheckBox { Content = "Использовать TLS", IsChecked = profile.UseTls, Margin = new Thickness(0, 8, 0, 0) };
            var form = new StackPanel();
            form.Children.Add(name); form.Children.Add(host); form.Children.Add(port);
            form.Children.Add(prefix); form.Children.Add(username); form.Children.Add(password); form.Children.Add(tls);
            foreach (var child in form.Children) { var element = child as FrameworkElement; if (element != null) element.Margin = new Thickness(0, 0, 0, 7); }
            var dialog = new ContentDialog {
                Title = existing == null ? "Новый MQTT-профиль" : "Настройки MQTT-профиля",
                Content = new ScrollViewer { Content = new Border { Padding = new Thickness(16, 12, 16, 16), Child = form }, MaxHeight = 520 },
                PrimaryButtonText = "Сохранить", SecondaryButtonText = "Отмена"};
            dialog.PrimaryButtonClick += (sender, args) =>
            {
                int portNumber;
                if (String.IsNullOrWhiteSpace(name.Text) || name.Text.Trim().Length > 64 ||
                    (host.Text ?? "").Length > 512 || !Int32.TryParse(port.Text, out portNumber) ||
                    portNumber < 1 || portNumber > 65535 || String.IsNullOrWhiteSpace(prefix.Text) ||
                    prefix.Text.Length > 128 || (username.Text ?? "").Length > 256 || password.Password.Length > 512)
                {
                    args.Cancel = true;
                    StatusText.Text = "Проверь название, адрес, порт (1–65535), prefix, логин и пароль.";
                    return;
                }
                profile.Name = name.Text.Trim(); profile.Host = (host.Text ?? "").Trim();
                profile.Port = portNumber.ToString(); profile.Prefix = prefix.Text.Trim().Trim('/');
                profile.Username = username.Text ?? ""; profile.Password = password.Password ?? "";
                profile.UseTls = tls.IsChecked == true;
                if (existing == null) profiles.Add(profile);
                else {
                    int index = profiles.FindIndex(item => item.Id == profile.Id);
                    if (index >= 0) profiles[index] = profile;
                }
                try {
                    SaveMqttProfiles(profiles);
                    SaveSelectedMqttProfileId(profile.Id);
                    dialog.Hide();
                    ShowMqttSettings();
                }
                catch (Exception ex) { args.Cancel = true; StatusText.Text = "Не удалось сохранить профиль: " + ex.Message; }
            };
            await ShowAndroidDialogAsync(dialog);
        }

        private List<MqttProfileModel> LoadMqttProfiles()
        {
            string path = System.IO.Path.Combine(ApplicationData.Current.LocalFolder.Path, MqttProfilesFileName);
            List<MqttProfileModel> profiles = null;
            if (System.IO.File.Exists(path))
            {
                try {
                    profiles = JsonConvert.DeserializeObject<List<MqttProfileModel>>(System.IO.File.ReadAllText(path, Encoding.UTF8));
                } catch (Exception ex) {
                    MarfaCoreDiagnostics.Log("MQTT profiles load failed: " + ex.Message);
                    throw new InvalidOperationException("Файл профилей MQTT повреждён. Старые данные не перезаписаны.", ex);
                }
            }
            if (profiles == null) profiles = new List<MqttProfileModel>();
            profiles = profiles.Where(item => item != null && !String.IsNullOrWhiteSpace(item.Id))
                .Take(8).ToList();
            if (profiles.Count == 0)
            {
                profiles.Add(new MqttProfileModel {
                    Name = "Основной",
                    Host = ReadMqttSetting("host", ""),
                    Port = ReadMqttSetting("port", "1883"),
                    Prefix = ReadMqttSetting("prefix", "IoTManager"),
                    Username = ReadMqttSetting("username", ""),
                    Password = ReadMqttSetting("password", ""),
                    UseTls = ReadMqttSetting("tls", "false") == "true"
                });
                SaveMqttProfiles(profiles);
            }
            return profiles;
        }

        private void SaveMqttProfiles(IList<MqttProfileModel> profiles)
        {
            if (profiles == null || profiles.Count == 0 || profiles.Count > 8)
                throw new InvalidOperationException("Количество MQTT-профилей должно быть от 1 до 8.");
            foreach (var profile in profiles)
            {
                if (profile == null || String.IsNullOrWhiteSpace(profile.Id) ||
                    String.IsNullOrWhiteSpace(profile.Name) || profile.Name.Length > 64 ||
                    (profile.Host ?? "").Length > 512 || (profile.Prefix ?? "").Length > 128 ||
                    (profile.Username ?? "").Length > 256 || (profile.Password ?? "").Length > 512)
                    throw new InvalidOperationException("Параметры MQTT-профиля не прошли проверку.");
            }
            string path = System.IO.Path.Combine(ApplicationData.Current.LocalFolder.Path, MqttProfilesFileName);
            string temp = path + ".tmp";
            System.IO.File.WriteAllText(temp, JsonConvert.SerializeObject(profiles), new UTF8Encoding(false));
            if (System.IO.File.Exists(path)) UwpFileOperations.ReplaceFile(temp, path);
            else System.IO.File.Move(temp, path);
        }

        private string GetSelectedMqttProfileId(IList<MqttProfileModel> profiles)
        {
            object stored;
            string id = ApplicationData.Current.LocalSettings.Values.TryGetValue(SelectedMqttProfileKey, out stored)
                ? Convert.ToString(stored) : "";
            if (profiles.Any(item => String.Equals(item.Id, id, StringComparison.Ordinal))) return id;
            id = profiles[0].Id;
            SaveSelectedMqttProfileId(id);
            return id;
        }

        private void SaveSelectedMqttProfileId(string id)
        {
            ApplicationData.Current.LocalSettings.Values[SelectedMqttProfileKey] = id ?? "";
        }

        private MqttProfileModel GetSelectedMqttProfile()
        {
            var profiles = LoadMqttProfiles();
            string id = GetSelectedMqttProfileId(profiles);
            return profiles.FirstOrDefault(item => String.Equals(item.Id, id, StringComparison.Ordinal)) ?? profiles[0];
        }

        private string HistoryDeviceKey(string deviceId)
        {
            string profileId = ReadMqttSetting(ActiveMqttProfileKey, "");
            return String.IsNullOrWhiteSpace(profileId) ? (deviceId ?? "") : profileId + "::" + (deviceId ?? "");
        }

        private string ReadMqttSetting(string key, string fallback)
        {
            object value;
            return ApplicationData.Current.LocalSettings.Values.TryGetValue("mqtt_" + key, out value)
                ? Convert.ToString(value) : fallback;
        }

        private void SaveMqttSetting(string key, string value)
        {
            value = value ?? "";
            int maxLength = key == "host" ? 512 : key == "prefix" ? 128 :
                key == "username" || key == "password" ? 512 :
                key == ActiveMqttProfileKey || key == SelectedMqttProfileKey ? 64 : 16;
            if (value.Length > maxLength)
            {
                MarfaCoreDiagnostics.Log("MQTT setting was not saved because it exceeds the safe length: " + key);
                return;
            }
            ApplicationData.Current.LocalSettings.Values["mqtt_" + key] = value;
        }

        private async void TryRestoreMqttConnection()
        {
            if (_mqtt.IsConnected) return;
            try
            {
                var profile = GetSelectedMqttProfile();
                int port;
                if (String.IsNullOrWhiteSpace(profile.Host) || !Int32.TryParse(profile.Port, out port) ||
                    port < 1 || port > 65535 || String.IsNullOrWhiteSpace(profile.Prefix))
                    return;
                SaveMqttSetting(ActiveMqttProfileKey, profile.Id);
                await _mqtt.StartAsync(new MqttConnectionSettings {
                    Host = profile.Host, Port = port, Prefix = profile.Prefix,
                    Username = profile.Username, Password = profile.Password, UseTls = profile.UseTls
                });
            }
            catch (Exception ex) { StatusText.Text = "Не удалось восстановить MQTT: " + ex.Message; }
        }
        private void UdpSettings_Click(object sender, RoutedEventArgs e)
        {
            try { ShowUdpSettings(); }
            catch (Exception ex) { ShowSectionFailure("UDP", ex); }
        }

        private void ShowUdpSettings()
        {
            SetSection("UDP", "UDP устройства", "Обнаружение ESP32 в локальной сети. UDP передаёт сетевые сведения, а показания датчиков и управление продолжают работать через MQTT.");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();

            var panel = new StackPanel { Margin = new Thickness(0) };
            panel.Children.Add(new TextBlock {
                Text = "UDP устройства",
                FontSize = AndroidDp.ToSp(24, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:24",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244))
            });
            panel.Children.Add(new TextBlock {
                Text = "Обнаружение ESP32 в локальной сети. Устройства объявляются примерно раз в минуту. UDP передаёт сетевые сведения, а не показания датчиков.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)),
                Margin = new Thickness(0, 0, 0, 8)
            });
            panel.Children.Add(new TextBlock {
                Text = "UDP-приёмник работает независимо от этого экрана. Последние объявления обновляются автоматически.",
                TextWrapping = TextWrapping.Wrap,
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 144, 202, 249))
            });
            panel.Children.Add(new TextBlock {
                Text = "Broadcast: 255.255.255.255 · UDP порт: 4210",
                FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)),
                Margin = new Thickness(0, 4, 0, 0)
            });
            _udpDiagnosticLabel = new TextBlock {
                Text = _udpDiagnostic ?? "",
                FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 193, 7)),
                Margin = new Thickness(0, 4, 0, 8)
            };
            panel.Children.Add(_udpDiagnosticLabel);

            DashboardHost.Children.Add(panel);
            RenderUdpDeviceList(_udpDiscovery.GetSnapshot());
            ApplyTextScaleToTree(panel);
            StatusText.Text = _udpDiagnostic;
        }

        private void RenderUdpDeviceList(IList<UdpDiscoveredDevice> devices)
        {
            if (PageTitle.Text != "UDP") return;
            var old = DashboardHost.Children.OfType<StackPanel>().FirstOrDefault(x => Convert.ToString(x.Tag) == "udp-device-list");
            if (old != null) DashboardHost.Children.Remove(old);
            devices = devices ?? new List<UdpDiscoveredDevice>();
            var list = new StackPanel { Tag = "udp-device-list", Margin = new Thickness(0, 4, 0, 0) };
            list.Children.Add(new TextBlock {
                Text = "Найдено устройств: " + devices.Count,
                FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Margin = new Thickness(0, 0, 0, 4)
            });
            if (devices.Count == 0)
            {
                list.Children.Add(new TextBlock {
                    Text = "Пока нет сохранённых объявлений. Приём UDP продолжается; список заполнится после пакета от ESP32.",
                    FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178))
                });
            }
            else
            {
                foreach (var device in devices)
                {
                    var cardBody = new StackPanel();
                    cardBody.Children.Add(new TextBlock {
                        Text = String.IsNullOrWhiteSpace(device.Name)
                            ? (String.IsNullOrWhiteSpace(device.Id) ? device.Wg : device.Id)
                            : device.Name,
                        FontSize = AndroidDp.ToSp(17, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:17",
                        FontWeight = Windows.UI.Text.FontWeights.SemiBold
                    });
                    var ipRow = new Grid { Margin = new Thickness(0, 2, 0, 0) };
                    ipRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    ipRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var ip = new TextBlock {
                        Text = "IP: " + device.Ip,
                        FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 144, 202, 249)),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    Grid.SetColumn(ip, 0);
                    ipRow.Children.Add(ip);
                    var copyIp = AndroidOutlinedButton("Копировать IP");
                    copyIp.Click += (sender, args) =>
                    {
                        var package = new Windows.ApplicationModel.DataTransfer.DataPackage();
                        package.SetText(device.Ip ?? "");
                        Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(package);
                        StatusText.Text = "IP " + device.Ip + " скопирован.";
                    };
                    Grid.SetColumn(copyIp, 1);
                    ipRow.Children.Add(copyIp);
                    cardBody.Children.Add(ipRow);
                    if (!String.IsNullOrWhiteSpace(device.Id))
                        cardBody.Children.Add(new TextBlock {
                            Text = "ID: " + device.Id,
                            FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178))
                        });
                    if (!String.IsNullOrWhiteSpace(device.Wg))
                        cardBody.Children.Add(new TextBlock {
                            Text = "WG: " + device.Wg,
                            FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178))
                        });
                    if (!String.IsNullOrWhiteSpace(device.Status))
                        cardBody.Children.Add(new TextBlock {
                            Text = "Статус: " + device.Status,
                            FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178))
                        });
                    if (!String.IsNullOrWhiteSpace(device.FirmwareVersion))
                        cardBody.Children.Add(new TextBlock {
                            Text = "Версия прошивки: " + device.FirmwareVersion,
                            FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                            Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178))
                        });
                    cardBody.Children.Add(new TextBlock {
                        Text = "Последнее объявление: " + device.LastSeenAt.ToLocalTime().ToString("HH:mm:ss"),
                        FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178))
                    });
                    list.Children.Add(new Border {
                        Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43)),
                        CornerRadius = new CornerRadius(10),
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(12, 10, 12, 10),
                        Margin = new Thickness(0, 6, 0, 2),
                        Child = cardBody
                    });
                }
            }
            DashboardHost.Children.Add(list);
            ApplyTextScaleToTree(list);
        }

        private void MenuMarfa_Click(object sender, RoutedEventArgs e)
        {
            ShowMarfa();
            _menuOpen = false;
            if (ActualWidth < 720)
            {
                MenuColumn.Width = new GridLength(0);
                SideMenu.Visibility = Visibility.Collapsed;
            }
        }

        private void Cleanup_Click(object sender, RoutedEventArgs e)
        {
            SetSection("Очистка приложения", "Очистка приложения",
                "Безопасная очистка временных данных. Настройки MQTT, сценарии и голосовые команды сохраняются.");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();

            var panel = new StackPanel { Margin = new Thickness(0) };
            panel.Children.Add(new TextBlock {
                Text = "Очистка приложения", FontSize = AndroidDp.ToSp(24, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:24",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244))
            });
            panel.Children.Add(new TextBlock {
                Text = "Удаляются только временные данные и устаревшие точки истории. Настройки MQTT, сценарии, обученные команды и текущие настройки виджетов не затрагиваются.",
                TextWrapping = TextWrapping.Wrap, FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178))
            });

            var cardContent = new StackPanel();
            cardContent.Children.Add(new TextBlock {
                Text = "Что очищается", FontSize = AndroidDp.ToSp(17, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:17",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold
            });
            cardContent.Children.Add(new TextBlock { Text = "• временные файлы в LocalCacheFolder", FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)) });
            cardContent.Children.Add(new TextBlock { Text = "• точки истории старше 7 дней", FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)) });
            cardContent.Children.Add(new TextBlock { Text = "• журналы — только при выборе второй кнопки", FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)) });
            cardContent.Children.Add(new TextBlock {
                Text = "Сценарии, MQTT-профили и обученные голосовые команды сохраняются.",
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)),
                Margin = new Thickness(0, 6, 0, 0)
            });
            panel.Children.Add(new Border {
                Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43)),
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14),
                Margin = new Thickness(0, 8, 0, 6),
                Child = cardContent
            });

            var result = new TextBlock {
                Text = "Очистка ещё не выполнялась.",
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)),
                Margin = new Thickness(0, 8, 0, 0)
            };
            var clear = AndroidFilledButton("Очистить временные данные");
            clear.HorizontalAlignment = HorizontalAlignment.Stretch;
            clear.Click += async (sender2, args) => await RunSafeCleanupAsync(false, result);
            var clearWithLogs = AndroidOutlinedButton("Очистить временные данные и журналы");
            clearWithLogs.HorizontalAlignment = HorizontalAlignment.Stretch;
            clearWithLogs.Margin = new Thickness(0, 4, 0, 0);
            clearWithLogs.Click += async (sender2, args) => await RunSafeCleanupAsync(true, result);
            panel.Children.Add(clear);
            panel.Children.Add(clearWithLogs);
            panel.Children.Add(new Border {
                Height = 1,
                Background = new SolidColorBrush(Color.FromArgb(255, 72, 72, 72)),
                Margin = new Thickness(0, 8, 0, 8)
            });
            panel.Children.Add(result);
            DashboardHost.Children.Add(panel);
            ApplyTextScaleToTree(panel);
        }

        private async Task RunSafeCleanupAsync(bool clearLogs, TextBlock result)
        {
            try
            {
                var cacheItems = await ApplicationData.Current.LocalCacheFolder.GetItemsAsync();
                int cacheItemsDeleted = 0;
                foreach (var item in cacheItems)
                {
                    await item.DeleteAsync();
                    cacheItemsDeleted++;
                }

                long cutoff = DateTimeOffset.UtcNow.AddDays(-7).ToUnixTimeMilliseconds();
                int historyPointsDeleted = await _historyStore.PruneBeforeAsync(cutoff);
                if (clearLogs) _diagnostics.Clear();

                string report = "Удалено временных объектов: " + cacheItemsDeleted +
                    "\nУдалено точек истории старше 7 дней: " + historyPointsDeleted;
                if (clearLogs) report += "\nЖурналы очищены.";
                result.Text = report;
                StatusText.Text = "Безопасная очистка завершена.";
                if (clearLogs && PageTitle.Text == "Журнал") RenderJournalEntries();
            }
            catch (Exception ex)
            {
                result.Text = "Не удалось завершить очистку: " + ex.Message;
                StatusText.Text = "Ошибка очистки временных данных.";
            }
        }

        private async void DownloadWidgetDesigner_Click(object sender, RoutedEventArgs e)
        {
            _menuOpen = false;
            if (ActualWidth < 720)
            {
                MenuColumn.Width = new GridLength(0);
                SideMenu.Visibility = Visibility.Collapsed;
            }

            var dialog = new ContentDialog
            {
                Title = "Скачать редактор виджетов?",
                Content = "Откроется официальная страница загрузки Marfa Widget Designer для Windows. ZIP-архив нужно сохранить на компьютере с Windows и распаковать перед запуском.",
                PrimaryButtonText = "Перейти к загрузке",
                SecondaryButtonText = "Отмена"};
            if (await ShowAndroidDialogAsync(dialog) != ContentDialogResult.Primary) return;

            try
            {
                var downloadUri = new Uri("https://github.com/yasn198020-jpg/DevBridge/releases/latest/download/MarfaWidgetDesigner-win-x64.zip");
                bool launched = await Windows.System.Launcher.LaunchUriAsync(downloadUri);
                StatusText.Text = launched
                    ? "Открыта загрузка Marfa Widget Designer для Windows."
                    : "Windows не смогла открыть страницу загрузки редактора.";
            }
            catch (Exception ex)
            {
                StatusText.Text = "Не удалось открыть загрузку редактора: " + ex.Message;
            }
        }

        private void DeleteWidgets_Click(object sender, RoutedEventArgs e)
        {
            _menuOpen = false;
            if (ActualWidth < 720)
            {
                MenuColumn.Width = new GridLength(0);
                SideMenu.Visibility = Visibility.Collapsed;
            }
            ShowDeleteWidgets();
        }

        private void ShowDeleteWidgets()
        {
            SetSection("Обслуживание", "Удаление элемента",
                "Удаление выполняется только локально. Команды удаления на ESP32 не отправляются. Если элемент снова передаст CONFIG, он автоматически появится в приложении.");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();

            var panel = new StackPanel { Margin = new Thickness(0) };
            var widgets = _mqtt.GetSnapshot()
                .SelectMany(device => device.Widgets.Select(widget => new { Device = device, Widget = widget }))
                .OrderBy(item => item.Device.Name)
                .ThenBy(item => item.Widget.Page)
                .ThenBy(item => item.Widget.Order)
                .ThenBy(item => item.Widget.Title)
                .ToList();

            if (widgets.Count == 0)
            {
                panel.Children.Add(new TextBlock
                {
                    Text = "Сейчас нет обнаруженных элементов. Они появятся здесь после получения CONFIG от ESP32.",
                    FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                    TextWrapping = TextWrapping.Wrap,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 185, 187, 198)),
                    Margin = new Thickness(0, 12, 0, 12)
                });
            }
            else
            {
                foreach (var item in widgets)
                {
                    var device = item.Device;
                    var widget = item.Widget;
                    var cardContent = new Grid();
                    cardContent.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    cardContent.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var details = new StackPanel();
                    details.Children.Add(new TextBlock
                    {
                        Text = String.IsNullOrWhiteSpace(widget.Title) ? widget.Id : widget.Title,
                        Margin = new Thickness(0, 0, 0, 3),
                        FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16",
                        FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
                        TextWrapping = TextWrapping.Wrap
                    });

                    string kind;
                    switch ((widget.Type ?? "").Trim().ToUpperInvariant())
                    {
                        case "TOGGLE": kind = "Переключатель / реле"; break;
                        case "BUTTON": kind = "Кнопка"; break;
                        case "INPUT": kind = "Поле ввода"; break;
                        case "VALUE": kind = "Датчик / значение"; break;
                        default: kind = "Статус"; break;
                    }
                    var muted = new SolidColorBrush(Color.FromArgb(255, 185, 187, 198));
                    details.Children.Add(new TextBlock
                    {
                        Text = "Тип: " + kind,
                        Margin = new Thickness(0, 0, 0, 3),
                        FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                        Foreground = muted,
                        TextWrapping = TextWrapping.Wrap
                    });
                    details.Children.Add(new TextBlock
                    {
                        Text = "ID: " + widget.Id,
                        FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                        Foreground = muted,
                        TextWrapping = TextWrapping.Wrap
                    });
                    details.Children.Add(new TextBlock
                    {
                        Text = "Устройство: " + (String.IsNullOrWhiteSpace(device.Name) ? device.Id : device.Name),
                        FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                        Foreground = muted,
                        TextWrapping = TextWrapping.Wrap
                    });
                    details.Children.Add(new TextBlock
                    {
                        Text = "Значение: " + (String.IsNullOrWhiteSpace(widget.Value) ? "нет значения" : widget.Value) +
                            " · " + (device.Online ? "онлайн" : "офлайн"),
                        FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                        Foreground = device.Online
                            ? new SolidColorBrush(Color.FromArgb(255, 129, 199, 132)) : muted,
                        TextWrapping = TextWrapping.Wrap
                    });
                    cardContent.Children.Add(details);

                    var remove = AndroidOutlinedButton("Удалить");
                    remove.VerticalAlignment = VerticalAlignment.Center;
                    remove.Margin = new Thickness(8, 0, 0, 0);
                    Grid.SetColumn(remove, 1);
                    cardContent.Children.Add(remove);

                    string deviceId = device.Id;
                    string widgetId = widget.Id;
                    string widgetTitle = String.IsNullOrWhiteSpace(widget.Title) ? widget.Id : widget.Title;
                    remove.Click += async (sender, args) =>
                    {
                        var confirm = new ContentDialog
                        {
                            Title = "Удалить элемент?",
                            Content = "«" + widgetTitle + "» будет удалён только из локального списка приложения. ESP32 продолжит работать как прежде.",
                            PrimaryButtonText = "Удалить",
                            SecondaryButtonText = "Отмена"};
                        if (await ShowAndroidDialogAsync(confirm) != ContentDialogResult.Primary) return;

                        if (_mqtt.RemoveWidgetLocally(deviceId, widgetId))
                        {
                            SetDeviceSnapshot(_mqtt.GetSnapshot(), false);
                            ShowDeleteWidgets();
                            StatusText.Text = "Элемент удалён локально. Настройки ESP32 и сохранённая история не изменены.";
                        }
                        else
                        {
                            StatusText.Text = "Не удалось удалить элемент из локального списка.";
                        }
                    };

                    panel.Children.Add(new Border
                    {
                        Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43)),
                        BorderThickness = new Thickness(0),
                        CornerRadius = new CornerRadius(10),
                        Padding = new Thickness(12, 10,
                            12, 10),
                        Margin = new Thickness(0, 5, 0, 5),
                        Child = cardContent
                    });
                }
            }

            var refresh = AndroidOutlinedButton("Обновить список");
            refresh.Margin = new Thickness(0, 8, 0, 0);
            refresh.Click += (sender, args) =>
            {
                SetDeviceSnapshot(_mqtt.GetSnapshot(), false);
                ShowDeleteWidgets();
            };
            panel.Children.Add(refresh);
            DashboardHost.Children.Add(panel);
            ApplyTextScaleToTree(panel);
        }

        private void MarfaTest_Click(object sender, RoutedEventArgs e)
        {
            _menuOpen = false;
            if (ActualWidth < 720)
            {
                MenuColumn.Width = new GridLength(0);
                SideMenu.Visibility = Visibility.Collapsed;
            }
            ShowMarfaDiagnostics();
        }

        private void ShowMarfaDiagnostics()
        {
            SetSection("Марфа", "Проверка Марфы",
                "Диагностика понимания команд и системного распознавания речи Windows. Тесты не отправляют MQTT-команды.");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();

            var root = new StackPanel { Margin = new Thickness(0) };
            var title = new TextBlock
            {
                Text = "Диагностика Марфы",
                FontSize = AndroidDp.ToSp(24, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:24", FontWeight = Windows.UI.Text.FontWeights.SemiBold
            };
            title.Tag = "AndroidSp:24";
            root.Children.Add(title);

            var description = new TextBlock
            {
                Text = "Проверьте системный речевой движок, разбор команды и сценарное ядро. Все проверки выполняются локально: команды ESP32 не отправляются, настройки устройств не меняются.",
                FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 175, 175, 183)),
                Margin = new Thickness(0, 0, 0, 10)
            };
            root.Children.Add(description);

            var speechTitle = new TextBlock
            {
                Text = "ПРОВЕРКА РЕЧЕВОГО ДВИЖКА",
                FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 120, 210, 140)),
                Margin = new Thickness(0, 8, 0, 4)
            };
            root.Children.Add(speechTitle);
            var speechOutput = new TextBlock
            {
                Text = "Диагностика ещё не запускалась.",
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            var speechButton = AndroidOutlinedButton("Проверить системный русский (ru-RU)");
            speechButton.Margin = new Thickness(0, 0, 0, 6);
            speechButton.Click += async (sender, args) =>
            {
                speechButton.IsEnabled = false;
                speechButton.Content = "Проверка…";
                speechOutput.Text = "Проверяю системный речевой движок Windows…";
                try { await RunSpeechEngineDiagnosticsAsync(speechOutput); }
                finally
                {
                    speechButton.IsEnabled = true;
                    speechButton.Content = "Проверить системный русский (ru-RU)";
                }
            };
            root.Children.Add(speechButton);
            root.Children.Add(speechOutput);

            var commandTitle = new TextBlock
            {
                Text = "ПРОВЕРКА ПОНИМАНИЯ КОМАНД",
                FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 120, 210, 140)),
                Margin = new Thickness(0, 16, 0, 4)
            };
            root.Children.Add(commandTitle);

            var commandInput = new TextBox
            {
                Header = "Команда Марфе",
                Text = "Выключи автомат управления",
                AcceptsReturn = false,
                TextWrapping = TextWrapping.NoWrap,
                MinHeight = 48,
                FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility),
                Padding = new Thickness(12, 8, 12, 8),
                Tag = "AndroidSp:16"
            };
            var followUpInput = new TextBox
            {
                Header = "Ответ на уточнение (необязательно)",
                PlaceholderText = "Например: теплица",
                AcceptsReturn = false,
                TextWrapping = TextWrapping.NoWrap,
                MinHeight = 48,
                FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility),
                Padding = new Thickness(12, 8, 12, 8),
                Tag = "AndroidSp:16"
            };
            root.Children.Add(commandInput);
            root.Children.Add(followUpInput);

            var reportOutput = new TextBlock
            {
                Text = "Результат проверки появится здесь.",
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true
            };
            var reportSurface = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(255, 35, 35, 35)),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(12),
                Margin = new Thickness(0, 8, 0, 8),
                Child = new ScrollViewer
                {
                    Content = reportOutput,
                    Height = 190,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
                }
            };

            var runCommand = AndroidFilledButton("Проверить команду Марфы");
            runCommand.Margin = new Thickness(0, 8, 0, 0);
            runCommand.Click += (sender, args) =>
            {
                string command = (commandInput.Text ?? "").Trim();
                if (command.Length == 0)
                {
                    reportOutput.Text = "Введите команду для проверки.";
                    return;
                }

                var started = DateTimeOffset.UtcNow;
                var snapshot = BuildMarfaDeviceSnapshot();
                var engine = new MarfaCommandEngine(new StoredScenarioAdvisor(_marfaScenarioStore));
                var candidateTrace = engine.DiagnoseControlResolution(command, snapshot);
                var first = engine.Parse(command, snapshot);
                var report = new StringBuilder();
                report.AppendLine("КОМАНДА: " + command);
                report.AppendLine(candidateTrace);
                report.AppendLine("РЕЗУЛЬТАТ: " + first.Action);
                report.AppendLine("ОТВЕТ: " + first.Reply);
                report.AppendLine("ЦЕЛИ: " + String.Join(", ",
                    (first.ActionItems ?? new List<LocalCommandActionItem>())
                    .Select(item => item.DeviceId + "/" + item.WidgetId + "=" + item.Value)));
                if (first.Action == LocalCommandAction.CONTROL &&
                    first.ActionItems != null && first.ActionItems.Count > 0)
                {
                    var plan = IoTScenarioCommandPlanner.Plan(
                        first.ActionItems, snapshot, _marfaScenarioStore.GetAll());
                    report.AppendLine("ЗАВИСИМОСТИ: " + String.Join(", ",
                        plan.Prerequisites.Select(item => item.WidgetId + "=" + item.Value)));
                    report.AppendLine("ПОРЯДОК: " + String.Join(", ",
                        plan.Actions.Select(item => item.WidgetId + "=" + item.Value)));
                    report.AppendLine("БЛОКИРОВКА: " + (plan.BlockedReason ?? "нет"));
                }

                string followUp = (followUpInput.Text ?? "").Trim();
                if (followUp.Length > 0)
                {
                    report.AppendLine();
                    report.AppendLine("ПРОДОЛЖЕНИЕ ДИАЛОГА: " + followUp);
                    var follow = engine.Parse(followUp, snapshot);
                    report.AppendLine("РЕЗУЛЬТАТ: " + follow.Action);
                    report.AppendLine("ОТВЕТ: " + follow.Reply);
                    report.AppendLine("ЦЕЛИ: " + String.Join(", ",
                        (follow.ActionItems ?? new List<LocalCommandActionItem>())
                        .Select(item => item.DeviceId + "/" + item.WidgetId + "=" + item.Value)));
                    if (follow.Action == LocalCommandAction.CONTROL &&
                        follow.ActionItems != null && follow.ActionItems.Count > 0)
                    {
                        var plan = IoTScenarioCommandPlanner.Plan(
                            follow.ActionItems, snapshot, _marfaScenarioStore.GetAll());
                        report.AppendLine("ЗАВИСИМОСТИ: " + String.Join(", ",
                            plan.Prerequisites.Select(item => item.WidgetId + "=" + item.Value)));
                        report.AppendLine("ПОРЯДОК: " + String.Join(", ",
                            plan.Actions.Select(item => item.WidgetId + "=" + item.Value)));
                        report.AppendLine("БЛОКИРОВКА: " + (plan.BlockedReason ?? "нет"));
                    }
                }
                report.AppendLine();
                report.AppendLine("ВРЕМЯ: " +
                    (DateTimeOffset.UtcNow - started).TotalMilliseconds.ToString("0", CultureInfo.InvariantCulture) + " мс");
                report.AppendLine("MQTT: НЕ ОТПРАВЛЯЛСЯ");
                reportOutput.Text = report.ToString();
            };
            root.Children.Add(runCommand);
            root.Children.Add(reportSurface);

            var selfTestTitle = new TextBlock
            {
                Text = "АВТОМАТИЧЕСКИЕ ТЕСТЫ",
                FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 120, 210, 140)),
                Margin = new Thickness(0, 12, 0, 4)
            };
            root.Children.Add(selfTestTitle);

            var scenarioTests = AndroidOutlinedButton("Тесты сценарного ядра (без MQTT)");
            scenarioTests.Margin = new Thickness(0, 0, 0, 6);
            scenarioTests.Click += (sender, args) => reportOutput.Text = MarfaScenarioSelfTests.Run();
            root.Children.Add(scenarioTests);

            var languageTests = AndroidOutlinedButton("Тесты языка, уточнений и обученных команд");
            languageTests.Click += (sender, args) => reportOutput.Text = MarfaCoreSelfTests.Run();
            root.Children.Add(languageTests);

            var note = new TextBlock
            {
                Text = "Ограничение Windows: Android-тесты AudioRecord для переключения VOICE_RECOGNITION / MIC / CAMCORDER здесь неприменимы. Эта страница проверяет доступный Windows речевой движок и локальную логику Марфы; она не переключает физический аудиотракт.",
                FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 178)),
                Margin = new Thickness(0, 12, 0, 0)
            };
            root.Children.Add(note);

            DashboardHost.Children.Add(root);
            ApplyTextScaleToTree(root);
        }

        private async void ApplicationReadme_Click(object sender, RoutedEventArgs e)
        {
            _menuOpen = false;
            if (ActualWidth < 720)
            {
                MenuColumn.Width = new GridLength(0);
                SideMenu.Visibility = Visibility.Collapsed;
            }

            try
            {
                var file = await StorageFile.GetFileFromApplicationUriAsync(
                    new Uri("ms-appx:///Assets/app_readme.txt"));
                string content = await FileIO.ReadTextAsync(file);
                await ShowApplicationReadmeAsync(content);
            }
            catch (Exception ex)
            {
                var errorDialog = new ContentDialog
                {
                    Title = "README: руководство по приложению",
                    Content = "Не удалось открыть руководство: " + ex.Message,
                    PrimaryButtonText = "Закрыть",
                    RequestedTheme = ElementTheme.Light
                };
                await ShowAndroidDialogAsync(errorDialog);
            }
        }

        private async Task ShowApplicationReadmeAsync(string content)
        {
            var lines = (content ?? "").Replace("\r", "").Split('\n');
            var sectionStarts = new List<int>();
            for (int i = 0; i < lines.Length; i++)
            {
                int dot = lines[i].IndexOf(". ", StringComparison.Ordinal);
                int number;
                if (dot > 0 && Int32.TryParse(lines[i].Substring(0, dot), out number) &&
                    number > 0 && dot + 2 < lines[i].Length)
                    sectionStarts.Add(i);
            }

            int firstSection = sectionStarts.Count > 0 ? sectionStarts[0] : lines.Length;
            string intro = String.Join("\n", lines.Take(firstSection)).Trim();
            var document = new StackPanel
            {
                Background = new SolidColorBrush(Colors.White)
            };
            var documentContainer = new Border
            {
                Background = new SolidColorBrush(Colors.White),
                Padding = new Thickness(18),
                Child = document
            };

            var introText = new TextBlock
            {
                Text = intro,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", Foreground = new SolidColorBrush(Color.FromArgb(255, 32, 32, 32)),
                Margin = new Thickness(0, 0, 0, 14)
            };
            introText.Tag = "AndroidSp:14";
            document.Children.Add(introText);

            var contentsTitle = new TextBlock
            {
                Text = "СОДЕРЖАНИЕ",
                FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16", FontWeight = Windows.UI.Text.FontWeights.Bold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 32, 32, 32)),
                Margin = new Thickness(0, 0, 0, 6)
            };
            contentsTitle.Tag = "AndroidSp:16";
            document.Children.Add(contentsTitle);

            var scroll = new ScrollViewer
            {
                Height = 420,
                Background = new SolidColorBrush(Colors.White),
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = documentContainer
            };

            var sections = new List<StackPanel>();
            for (int index = 0; index < sectionStarts.Count; index++)
            {
                int start = sectionStarts[index];
                int end = index + 1 < sectionStarts.Count ? sectionStarts[index + 1] : lines.Length;
                string heading = lines[start].Trim();
                string body = String.Join("\n", lines.Skip(start + 1).Take(end - start - 1)).Trim();

                var section = new StackPanel
                {
                    Margin = new Thickness(0, 12, 0, 6),
                    Tag = heading
                };
                var headingText = new TextBlock
                {
                    Text = heading,
                    TextWrapping = TextWrapping.Wrap,
                    FontSize = AndroidDp.ToSp(17, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:17", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 32, 32, 32)),
                    Margin = new Thickness(0, 0, 0, 5)
                };
                headingText.Tag = "AndroidSp:17";
                var bodyText = new TextBlock
                {
                    Text = body,
                    TextWrapping = TextWrapping.Wrap,
                    IsTextSelectionEnabled = true,
                    FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", Foreground = new SolidColorBrush(Color.FromArgb(255, 48, 48, 48))
                };
                bodyText.Tag = "AndroidSp:14";
                section.Children.Add(headingText);
                section.Children.Add(bodyText);
                sections.Add(section);
            }

            foreach (var section in sections)
            {
                var target = section;
                var link = new Button
                {
                    Content = "• " + Convert.ToString(section.Tag),
                    HorizontalContentAlignment = HorizontalAlignment.Left,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Background = new SolidColorBrush(Colors.Transparent),
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(6, 5,
                        6, 5),
                    FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", Foreground = new SolidColorBrush(Color.FromArgb(255, 49, 95, 168))
                };
                link.Tag = "AndroidSp:14";
                link.Click += (sender, args) =>
                {
                    var transform = target.TransformToVisual(scroll);
                    var point = transform.TransformPoint(new Windows.Foundation.Point(0, 0));
                    scroll.ChangeView(null, Math.Max(0, point.Y + scroll.VerticalOffset), null);
                };
                document.Children.Add(link);
            }

            foreach (var section in sections) document.Children.Add(section);

            var topButton = new Button
            {
                Content = "К содержанию",
                HorizontalAlignment = HorizontalAlignment.Stretch,
                FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14", Margin = new Thickness(0, 0, 0, 6)
            };
            topButton.Tag = "AndroidSp:14";
            topButton.Click += (sender, args) => scroll.ChangeView(null, 0, null);

            var layout = new StackPanel
            {
                Background = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            layout.Children.Add(topButton);
            layout.Children.Add(scroll);

            var dialog = new ContentDialog
            {
                Title = "README: руководство по приложению",
                Content = layout,
                PrimaryButtonText = "Закрыть",
                RequestedTheme = ElementTheme.Light
            };
            await ShowAndroidDialogAsync(dialog);
        }

        private async void ExportDeviceProfile_Click(object sender, RoutedEventArgs e)
        {
            _menuOpen = false;
            if (ActualWidth < 720)
            {
                MenuColumn.Width = new GridLength(0);
                SideMenu.Visibility = Visibility.Collapsed;
            }

            try
            {
                var deviceInfo = new Windows.Security.ExchangeActiveSyncProvisioning.EasClientDeviceInformation();
                var display = Windows.Graphics.Display.DisplayInformation.GetForCurrentView();
                var bounds = Window.Current.Bounds;
                double scale = display.RawPixelsPerViewPixel > 0 ? display.RawPixelsPerViewPixel : 1.0;
                var snapshot = _mqtt.GetSnapshot();
                var profile = new
                {
                    schemaVersion = 1,
                    generatedAtUtc = DateTimeOffset.UtcNow.ToString("o"),
                    platform = "Windows",
                    device = new
                    {
                        manufacturer = deviceInfo.SystemManufacturer ?? "",
                        model = deviceInfo.SystemProductName ?? "",
                        sku = deviceInfo.SystemSku ?? "",
                        family = Windows.System.Profile.AnalyticsInfo.VersionInfo.DeviceFamily,
                        familyVersion = Windows.System.Profile.AnalyticsInfo.VersionInfo.DeviceFamilyVersion
                    },
                    application = new
                    {
                        name = "ESP32-AI-Control",
                        version = Windows.ApplicationModel.Package.Current.Id.Version.Major + "." +
                            Windows.ApplicationModel.Package.Current.Id.Version.Minor + "." +
                            Windows.ApplicationModel.Package.Current.Id.Version.Build + "." +
                            Windows.ApplicationModel.Package.Current.Id.Version.Revision,
                        userInterfaceScale = _uiScale
                    },
                    screen = new
                    {
                        // UWP view units are not Android dp. Keep the coordinate
                        // systems explicit instead of exporting misleading dp values.
                        coordinateSystem = "Windows effective view pixels",
                        widthViewPixels = bounds.Width,
                        heightViewPixels = bounds.Height,
                        orientation = bounds.Width >= bounds.Height ? "landscape" : "portrait",
                        rawPixelsPerViewPixel = scale,
                        widthPixels = (int)Math.Round(bounds.Width * scale),
                        heightPixels = (int)Math.Round(bounds.Height * scale),
                        windowsDisplayScalePercent = (int)Math.Round(scale * 100.0)
                    },
                    dashboard = new
                    {
                        deviceCount = snapshot.Count,
                        widgetCount = snapshot.Sum(device => device.Widgets.Count),
                        devices = snapshot.Select(device => new
                        {
                            id = device.Id,
                            name = device.Name,
                            online = device.Online,
                            widgets = device.Widgets.Select(widget => new
                            {
                                id = widget.Id,
                                title = widget.Title,
                                type = widget.Type,
                                page = widget.Page,
                                order = widget.Order,
                                unit = widget.Unit
                            }).ToList()
                        }).ToList()
                    },
                    capabilities = new
                    {
                        androidAppWidgetProviderMetricsAvailable = false,
                        androidSystemWidgetCornerRadiusAvailable = false,
                        dashboardWidgetInventoryAvailable = true
                    },
                    notes = new[]
                    {
                        "Windows effective view pixels are not Android dp; no dp values are inferred from them.",
                        "Windows does not expose Android AppWidget provider instances, provider min/max sizes, or the Android system widget corner radius.",
                        "Dashboard inventory contains app-managed MQTT widgets, not launcher widgets.",
                        "No MQTT broker credentials, passwords or connection secrets are included."
                    }
                };

                var picker = new Windows.Storage.Pickers.FileSavePicker
                {
                    SuggestedStartLocation = Windows.Storage.Pickers.PickerLocationId.DocumentsLibrary,
                    SuggestedFileName = "marfa-device-profile"
                };
                picker.FileTypeChoices.Add("JSON profile", new List<string> { ".json" });
                var file = await picker.PickSaveFileAsync();
                if (file == null) return;

                await Windows.Storage.FileIO.WriteTextAsync(file,
                    JsonConvert.SerializeObject(profile, Formatting.Indented), Windows.Storage.Streams.UnicodeEncoding.Utf8);
                StatusText.Text = "Профиль устройства сохранён: " + file.Name;
            }
            catch (Exception ex)
            {
                StatusText.Text = "Не удалось создать профиль устройства: " + ex.Message;
            }
        }

        private async void ClearLogs_Click(object sender, RoutedEventArgs e)
        {
            // Android dismisses the overflow menu as soon as this action is selected,
            // before displaying its confirmation AlertDialog.
            _menuOpen = false;
            if (ActualWidth < 720)
            {
                MenuColumn.Width = new GridLength(0);
                SideMenu.Visibility = Visibility.Collapsed;
            }

            var dialog = new ContentDialog {
                Title = "Очистить журналы",
                Content = "Удалить записи журнала событий, сохранённые приложением Windows?",
                PrimaryButtonText = "Очистить",
                SecondaryButtonText = "Отмена"};
            if (await ShowAndroidDialogAsync(dialog) != ContentDialogResult.Primary) return;

            try
            {
                // WP10 has one persisted application journal; it has no separate
                // Android background-diagnostics store to clear.
                _diagnostics.Clear();
                StatusText.Text = "Журнал событий приложения очищен.";
                if (PageTitle.Text == "Журнал") RenderJournalEntries();
            }
            catch (Exception ex)
            {
                StatusText.Text = "Не удалось очистить журнал событий: " + ex.Message;
            }
        }

        private void AppSettings_Click(object sender, RoutedEventArgs e) { ShowAppSettings(); }

        private void ShowAppSettings()
        {
            SetSection("Настройки", "Рабочий стол", "Параметры отображения и локальные данные приложения.");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();
            var panel = new StackPanel { Margin = new Thickness(0) };
            var lastUpdated = new CheckBox { Content = "Показывать время последнего обновления виджетов", IsChecked = _dashboardRenderer.ShowLastUpdated };
            lastUpdated.Checked += (sender, args) => SetLastUpdatedVisibility(true);
            lastUpdated.Unchecked += (sender, args) => SetLastUpdatedVisibility(false);
            panel.Children.Add(lastUpdated);
            panel.Children.Add(new TextBlock { Text = "Локальные данные", FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16", Margin = new Thickness(0, 18, 0, 6) });
            var clear = AndroidFilledButton("Очистить историю и служебные очереди");
            clear.Click += ClearLocalData_Click;
            panel.Children.Add(clear);
            var info = AndroidOutlinedButton("Информация о приложении");
            info.Margin = new Thickness(0, 8, 0, 0);
            info.Click += InfoButton_Click;
            panel.Children.Add(info);
            DashboardHost.Children.Add(panel);
            ApplyTextScaleToTree(panel);
            StatusText.Text = "Локальные данные хранятся на устройстве.";
        }

        private void GrantedPermissions_Click(object sender, RoutedEventArgs e) { ShowGrantedPermissions(); }

        private void ShowGrantedPermissions()
        {
            SetSection("Настройки", "Выданные разрешения", "Состояние возможностей, объявленных в манифесте Windows.");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();

            var panel = new StackPanel { Margin = new Thickness(0) };
            panel.Children.Add(new TextBlock {
                Text = "Windows не предоставляет приложению универсальный список разрешений и системных ограничений, как Android. Здесь показаны возможности из манифеста и фактическая проверка микрофона.",
                FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 170)),
                Margin = new Thickness(0, 0, 0, 12)
            });

            Action<string, string, string, Color> addPermissionCard = (title, status, detail, statusColor) =>
            {
                var card = new Border {
                    Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43)),
                    CornerRadius = new CornerRadius(12),
                    Padding = new Thickness(14, 12, 14, 12),
                    Margin = new Thickness(0, 0, 0, 8)
                };
                var content = new StackPanel();
                content.Children.Add(new TextBlock {
                    Text = title,
                    FontSize = AndroidDp.ToSp(17, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:17",
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(Colors.White),
                    TextWrapping = TextWrapping.Wrap
                });
                content.Children.Add(new TextBlock {
                    Text = status,
                    FontSize = AndroidDp.ToSp(11, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:11",
                    FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                    Foreground = new SolidColorBrush(statusColor),
                    Margin = new Thickness(0, 3, 0, 3)
                });
                content.Children.Add(new TextBlock {
                    Text = detail,
                    FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 170)),
                    TextWrapping = TextWrapping.Wrap
                });
                card.Child = content;
                panel.Children.Add(card);
            };

            var grantedColor = Color.FromArgb(255, 76, 175, 80);
            var neutralColor = Color.FromArgb(255, 170, 170, 170);
            addPermissionCard(
                "Интернет",
                "ЗАЯВЛЕНО В МАНИФЕСТЕ",
                "internetClient — используется для MQTT-подключений и проверки обновлений. Для этой возможности Windows не показывает отдельный переключатель доступа в приложении.",
                grantedColor
            );
            addPermissionCard(
                "Частная сеть",
                "ЗАЯВЛЕНО В МАНИФЕСТЕ",
                "privateNetworkClientServer — используется для поиска ESP32 и обмена данными по UDP в локальной сети.",
                grantedColor
            );

            var microphoneStatus = new TextBlock {
                Text = "ПРОВЕРКА НЕ ВЫПОЛНЕНА",
                FontSize = AndroidDp.ToSp(11, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:11", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(neutralColor),
                Margin = new Thickness(0, 3, 0, 3)
            };
            var microphoneDetail = new TextBlock {
                Text = "microphone — возможность объявлена в манифесте. Фактический доступ может быть запрещён в настройках конфиденциальности Windows.",
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13", Foreground = new SolidColorBrush(Color.FromArgb(255, 170, 170, 170)),
                TextWrapping = TextWrapping.Wrap
            };
            var microphoneCard = new Border {
                Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43)),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(14, 12, 14, 12),
                Margin = new Thickness(0, 0, 0, 8)
            };
            var microphoneContent = new StackPanel();
            microphoneContent.Children.Add(new TextBlock {
                Text = "Микрофон",
                FontSize = AndroidDp.ToSp(17, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:17", FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Colors.White)
            });
            microphoneContent.Children.Add(microphoneStatus);
            microphoneContent.Children.Add(microphoneDetail);
            var checkMicrophone = AndroidOutlinedButton("Проверить доступ к микрофону");
            checkMicrophone.Margin = new Thickness(0, 8, 0, 0);
            checkMicrophone.Click += async (sender, args) =>
            {
                checkMicrophone.IsEnabled = false;
                microphoneStatus.Text = "ПРОВЕРЯЮ ДОСТУП…";
                microphoneStatus.Foreground = new SolidColorBrush(neutralColor);
                try
                {
                    using (var capture = new Windows.Media.Capture.MediaCapture())
                    {
                        await capture.InitializeAsync();
                    }
                    microphoneStatus.Text = "ДОСТУП РАЗРЕШЁН";
                    microphoneStatus.Foreground = new SolidColorBrush(grantedColor);
                    microphoneDetail.Text = "Windows разрешила приложению инициализировать устройство захвата звука.";
                    StatusText.Text = "Доступ к микрофону подтверждён.";
                }
                catch (UnauthorizedAccessException)
                {
                    microphoneStatus.Text = "ДОСТУП ЗАПРЕЩЁН";
                    microphoneStatus.Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 67, 54));
                    microphoneDetail.Text = "Windows не разрешила доступ к микрофону. Проверьте настройки конфиденциальности и доступ приложений к микрофону.";
                    StatusText.Text = "Доступ к микрофону запрещён.";
                }
                catch (Exception ex)
                {
                    microphoneStatus.Text = "НЕ УДАЛОСЬ ПРОВЕРИТЬ";
                    microphoneStatus.Foreground = new SolidColorBrush(neutralColor);
                    microphoneDetail.Text = "Проверка не завершена: " + ex.Message;
                    StatusText.Text = "Не удалось проверить доступ к микрофону.";
                }
                finally
                {
                    checkMicrophone.IsEnabled = true;
                }
            };
            microphoneContent.Children.Add(checkMicrophone);
            microphoneCard.Child = microphoneContent;
            panel.Children.Add(microphoneCard);

            panel.Children.Add(new TextBlock {
                Text = "Статус «Заявлено в манифесте» подтверждает наличие capability в пакете, но не гарантирует доступность сети или оборудования в данный момент.",
                FontSize = AndroidDp.ToSp(12, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:12",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 145, 145, 145)),
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 4, 0, 0)
            });

            DashboardHost.Children.Add(panel);
            ApplyTextScaleToTree(panel);
            StatusText.Text = "Показаны возможности, объявленные приложением.";
        }

        private async void ClearLocalData_Click(object sender, RoutedEventArgs e)
        {
            var dialog = new ContentDialog {
                Title = "Очистить локальные данные?",
                Content = "Будут удалены история телеметрии, отложенные команды, сценарии автоматизации и сценарии Марфы. Настройки MQTT и голосовые команды останутся.",
                PrimaryButtonText = "Очистить", SecondaryButtonText = "Отмена"
            };
            if (await ShowAndroidDialogAsync(dialog) != ContentDialogResult.Primary) return;
            try
            {
                await _historyStore.ClearAsync();
                foreach (var item in _delayedCommandStore.GetAll()) _delayedCommandStore.Remove(item.Id);
                foreach (var item in _scenarioStore.GetAll())
                    if (!_scenarioStore.Delete(item.Id))
                        throw new IOException("Не удалось удалить автоматический сценарий: " + item.Title);
                foreach (var item in _marfaScenarioStore.GetAll()) _marfaScenarioStore.Delete(item.Id);
                _udpDiscovery.Clear();
                _diagnostics.Add("Settings", "Пользователь очистил историю, очередь отложенных команд, сценарии и список UDP-устройств.");
                StatusText.Text = "История, отложенные команды и сценарии очищены.";
            }
            catch (Exception ex) { StatusText.Text = "Ошибка очистки данных: " + ex.Message; }
        }
        private void TextSize_Click(object sender, RoutedEventArgs e)
        {
            SetSection("Размер текста", "Размер текста", "Масштаб текста как в Android. Размеры dp не изменяются.");
            DashboardHost.Visibility = Visibility.Visible;
            DashboardHost.Children.Clear();

            var panel = new StackPanel { Margin = new Thickness(0) };
            _scaleEditorPanel = panel;
            panel.Children.Add(new TextBlock {
                Text = "Выберите размер текста. Геометрия интерфейса остаётся в Android dp, меняется только текст в sp.",
                FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 16)
            });

            var valueText = new TextBlock {
                Text = Math.Round(_uiScale * 100).ToString(CultureInfo.InvariantCulture) + "%",
                FontSize = AndroidDp.ToSp(22, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:22",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 8)
            };

            // Every dimension below is Android dp converted only by display density.
            // User text scale is applied exclusively to FontSize values.
            var slider = new Slider {
                Minimum = 50, Maximum = 200, StepFrequency = 5,
                Value = Math.Max(50, Math.Min(200, Math.Round(_uiScale * 100))),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Height = 40
            };
            slider.ValueChanged += (sliderSender, args) =>
            {
                _uiScale = Math.Max(0.50, Math.Min(2.00, args.NewValue / 100.0));
                ApplicationData.Current.LocalSettings.Values["ui_scale"] =
                    _uiScale.ToString(CultureInfo.InvariantCulture);
                valueText.Text = Math.Round(_uiScale * 100).ToString(CultureInfo.InvariantCulture) + "%";
                if (_dashboardRenderer != null)
                {
                    // Updating the font factor never changes widget dimensions,
                    // chart geometry, or the screen's initial dp measurements.
                    _dashboardRenderer.FontScale = _uiScale * AndroidDp.TextScaleCompatibility;
                }
                ApplyTextScaleToTree(this, false);
                ApplyBottomNavigationTextScale();
                ApplyMenuButtonMetrics();
            };

            var scaleButtons = new Grid {
                Margin = new Thickness(8, 8, 0, 0),
                Height = 48
            };
            scaleButtons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            scaleButtons.ColumnDefinitions.Add(new ColumnDefinition());
            scaleButtons.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var decrease = new Button {
                Content = "−",
                Width = 32, Height = 32,
                MinWidth = 32, MinHeight = 32,
                FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16",
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center
            };
            var increase = new Button {
                Content = "+",
                Width = 32, Height = 32,
                MinWidth = 32, MinHeight = 32,
                FontSize = AndroidDp.ToSp(16, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:16",
                Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            slider.Margin = new Thickness(12, 0, 12, 0);
            Grid.SetColumn(slider, 1);
            Grid.SetColumn(increase, 2);
            scaleButtons.Children.Add(decrease);
            scaleButtons.Children.Add(slider);
            scaleButtons.Children.Add(increase);
            decrease.Click += (buttonSender, args) => slider.Value = Math.Max(50, slider.Value - 5);
            increase.Click += (buttonSender, args) => slider.Value = Math.Min(110, slider.Value + 5);
            panel.Children.Add(valueText);
            panel.Children.Add(scaleButtons);

            panel.Children.Add(new TextBlock {
                Text = "Минимум: 50%",
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13"
            });
            panel.Children.Add(new TextBlock {
                Text = "Максимум: 110%",
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                HorizontalAlignment = HorizontalAlignment.Right
            });

            var reset = new Button {
                Content = "Сбросить масштаб",
                FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 18, 0, 0)
            };
            reset.Click += (resetSender, args) => slider.Value = 100;
            panel.Children.Add(reset);
            panel.Children.Add(new TextBlock {
                Text = "Размер текста: 50–110%. По умолчанию 100%. При 100% используется половина стандартного масштаба Android 85%. Шаг — 5%. Размеры карточек и элементов управления не меняются.",
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 12, 0, 0)
            });
            DashboardHost.Children.Add(panel);

            // Initial render converts the newly-created dp geometry once; slider updates below are text-only.
            ApplyTextScaleToTree(this);
            ApplyMenuButtonMetrics();
            StatusText.Text = "Размер текста: " + Math.Round(_uiScale * 100) + "%.";
        }

        private static bool IsFiniteLayoutValue(double value)
        {
            return !Double.IsNaN(value) && !Double.IsInfinity(value) && value >= 0;
        }

        private static GridLength ScaleGridLength(GridLength value, double scale)
        {
            // Only absolute pixel tracks are scaled. Auto and Star tracks are
            // layout instructions and must retain their original semantics.
            return value.GridUnitType == GridUnitType.Pixel
                ? new GridLength(value.Value * scale, GridUnitType.Pixel)
                : value;
        }

        private static double ScaleLayoutValue(double value, double scale)
        {
            return IsFiniteLayoutValue(value) ? value * scale : value;
        }

        private static Thickness ScaleThickness(Thickness value, double scale)
        {
            return new Thickness(value.Left * scale, value.Top * scale,
                value.Right * scale, value.Bottom * scale);
        }

        private void DashboardHost_LayoutUpdated(object sender, object e)
        {
            if (_applyingDashboardTheme || DashboardHost == null) return;

            int childCount = VisualTreeHelper.GetChildrenCount(DashboardHost);
            DependencyObject firstChild = childCount > 0
                ? VisualTreeHelper.GetChild(DashboardHost, 0)
                : null;
            if (childCount == _lastThemedDashboardChildCount &&
                Object.ReferenceEquals(firstChild, _lastThemedDashboardRoot))
                return;

            _lastThemedDashboardChildCount = childCount;
            _lastThemedDashboardRoot = firstChild;
            _applyingDashboardTheme = true;
            try
            {
                // Every screen is built dynamically inside this host. Theme its
                // newly-created visual tree as soon as the new screen is laid out.
                ApplyTextScaleToTree(DashboardHost);
            }
            finally
            {
                _applyingDashboardTheme = false;
            }
        }

        private void ApplyAndroidControlStyle(FrameworkElement element)
        {
            object existingStyle;
            if (element == null || _androidStyledElements.TryGetValue(element, out existingStyle))
                return;

            _androidStyledElements.Add(element, new object());
            var androidFont = new FontFamily("Segoe UI");
            var textBlock = element as TextBlock;
            if (textBlock != null)
                textBlock.FontFamily = androidFont;

            var control = element as Control;
            if (control != null)
                control.FontFamily = androidFont;

            var button = element as Button;
            if (button != null)
            {
                if (button.Background == null)
                    button.Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43));
                // Android's base button() uses the panel surface and normal text color.
                // Filled/outlined/text variants provide their own dimensions and appearance.
                if (button.BorderBrush == null)
                    button.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43));
                // Do not impose the filled/outlined variant's 14x8dp padding on every button.
                // Variant-specific controls (including calendar and widget buttons) keep their authored sizes.
                if (button.Style == null && (Double.IsNaN(button.Width) || button.Width <= 0) &&
                    (Double.IsNaN(button.Height) || button.Height <= 0) &&
                    !(button.Content is Border) && button.MinHeight <= 0)
                    button.MinHeight = 48;
            }

            var textBox = element as TextBox;
            if (textBox != null)
            {
                if (textBox.Name == "AndroidWidgetInput")
                {
                    // The widget input has its own Android 4dp outline, 16dp
                    // horizontal inset and 56dp height. Do not layer UWP defaults over it.
                    textBox.MinHeight = Math.Max(textBox.MinHeight, 56);
                }
                else
                {
                    textBox.Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244));
                    textBox.Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43));
                    textBox.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 81, 74, 95));
                    textBox.BorderThickness = new Thickness(1);
                    string textBoxTag = textBox.Tag as string;
                    bool hasAndroidSpecificPadding = Object.Equals(textBox.Tag, "AndroidCustomPadding") ||
                        (textBoxTag != null && textBoxTag.StartsWith("AndroidSp:", StringComparison.Ordinal));
                    if (!hasAndroidSpecificPadding)
                        textBox.Padding = new Thickness(12, 4, 12, 4);
                    textBox.MinHeight = Math.Max(textBox.MinHeight, 48);
                }
            }

            var comboBox = element as ComboBox;
            if (comboBox != null)
            {
                comboBox.Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244));
                comboBox.Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43));
                comboBox.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 81, 74, 95));
                comboBox.BorderThickness = new Thickness(1);
                if (!Object.Equals(comboBox.Tag, "AndroidCustomPadding"))
                    comboBox.Padding = new Thickness(12, 10, 12, 10);
                comboBox.MinHeight = Math.Max(comboBox.MinHeight, 48);
            }

            var checkBox = element as CheckBox;
            if (checkBox != null)
            {
                checkBox.Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244));
                checkBox.Padding = new Thickness(8);
                checkBox.MinHeight = Math.Max(checkBox.MinHeight, 48);
            }

            var radioButton = element as RadioButton;
            if (radioButton != null)
            {
                radioButton.Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244));
                radioButton.MinHeight = Math.Max(radioButton.MinHeight, 40);
            }

            var passwordBox = element as PasswordBox;
            if (passwordBox != null)
            {
                passwordBox.Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244));
                passwordBox.Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43));
                passwordBox.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 81, 74, 95));
                passwordBox.BorderThickness = new Thickness(1);
                string passwordBoxTag = passwordBox.Tag as string;
                bool hasAndroidPasswordPadding = Object.Equals(passwordBox.Tag, "AndroidCustomPadding") ||
                    (passwordBoxTag != null && passwordBoxTag.StartsWith("AndroidSp:", StringComparison.Ordinal));
                if (!hasAndroidPasswordPadding)
                    passwordBox.Padding = new Thickness(12, 4, 12, 4);
                passwordBox.MinHeight = Math.Max(passwordBox.MinHeight, 48);
            }

            var toggleSwitch = element as ToggleSwitch;
            if (toggleSwitch != null)
            {
                toggleSwitch.Foreground = new SolidColorBrush(Color.FromArgb(255, 244, 244, 244));
                toggleSwitch.MinHeight = Math.Max(toggleSwitch.MinHeight, 32);
            }

            var slider = element as Slider;
            if (slider != null)
                slider.Foreground = new SolidColorBrush(Color.FromArgb(255, 208, 188, 255));

            var progressBar = element as ProgressBar;
            if (progressBar != null)
                progressBar.Foreground = new SolidColorBrush(Color.FromArgb(255, 208, 188, 255));

            var border = element as Border;
            if (border != null && border.Child != null)
            {
                bool hasCardPadding = border.Padding.Left > 0 || border.Padding.Top > 0 ||
                    border.Padding.Right > 0 || border.Padding.Bottom > 0;
                bool hasCardRadius = border.CornerRadius.TopLeft > 0 ||
                    border.CornerRadius.TopRight > 0 || border.CornerRadius.BottomLeft > 0 ||
                    border.CornerRadius.BottomRight > 0;
                if (hasCardPadding || hasCardRadius)
                {
                    var cardBackground = border.Background as SolidColorBrush;
                    if (border.Background == null || (cardBackground != null && cardBackground.Color.A == 0))
                        border.Background = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43));
                    var cardBorder = border.BorderBrush as SolidColorBrush;
                    if (border.BorderBrush == null || (cardBorder != null && cardBorder.Color.A == 0))
                        border.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 69, 65, 77));
                    if (border.BorderThickness.Left == 0 && border.BorderThickness.Top == 0 &&
                        border.BorderThickness.Right == 0 && border.BorderThickness.Bottom == 0)
                        border.BorderThickness = new Thickness(1);
                    if (!hasCardRadius)
                        border.CornerRadius = new CornerRadius(12);
                }
            }
        }

        private void ApplyBottomNavigationTextScale()
        {
            double scale = _uiScale * AndroidDp.TextScaleCompatibility;

            // Match Android: the outer bar height is responsive, but the
            // indicator geometry and item padding are fixed Android dp.
            // Never derive the capsule from the remaining bar height and never
            // multiply dp geometry by the user's text/interface scale.
            double iconContainerWidth = AndroidDp.ToView(64);
            double iconContainerHeight = AndroidDp.ToView(32);
            double iconContainerRadius = AndroidDp.ToView(16);
            double iconContainerBottomMargin = AndroidDp.ToView(4);
            double itemVerticalPadding = AndroidDp.ToView(4);
            double iconSize = AndroidDp.ToSp(22, scale);

            if (BottomNavigationBorder != null)
                BottomNavigationBorder.Padding = new Thickness(AndroidDp.ToView(2));

            Button[] navigationButtons = { HomeNav, MarfaNav, CommandsNav, HistoryNav, PendingNav };
            foreach (var button in navigationButtons)
            {
                if (button == null) continue;
                button.Padding = new Thickness(0, itemVerticalPadding, 0, itemVerticalPadding);
            }

            Border[] iconContainers =
            {
                FindName("HomeNavIconContainer") as Border,
                FindName("MarfaNavIconContainer") as Border,
                FindName("CommandsNavIconContainer") as Border,
                FindName("HistoryNavIconContainer") as Border,
                FindName("PendingNavIconContainer") as Border
            };
            foreach (var container in iconContainers)
            {
                if (container == null) continue;
                container.Width = iconContainerWidth;
                container.Height = iconContainerHeight;
                container.CornerRadius = new CornerRadius(iconContainerRadius);
                container.Margin = new Thickness(0, 0, 0, iconContainerBottomMargin);
            }

            if (HomeNavIcon != null) { HomeNavIcon.Width = iconSize; HomeNavIcon.Height = iconSize; }
            if (MarfaNavIcon != null) { MarfaNavIcon.Width = iconSize; MarfaNavIcon.Height = iconSize; }
            if (CommandsNavIcon != null) { CommandsNavIcon.Width = iconSize; CommandsNavIcon.Height = iconSize; }
            if (HistoryNavIcon != null) { HistoryNavIcon.Width = iconSize; HistoryNavIcon.Height = iconSize; }
            if (PendingNavIcon != null) { PendingNavIcon.Width = iconSize; PendingNavIcon.Height = iconSize; }

            if (HomeNavLabel != null) { HomeNavLabel.FontSize = AndroidDp.ToSp(12, scale); HomeNavLabel.Tag = "AndroidSp:12"; }
            if (MarfaNavLabel != null) { MarfaNavLabel.FontSize = AndroidDp.ToSp(12, scale); MarfaNavLabel.Tag = "AndroidSp:12"; }
            if (CommandsNavLabel != null) { CommandsNavLabel.FontSize = AndroidDp.ToSp(12, scale); CommandsNavLabel.Tag = "AndroidSp:12"; }
            if (HistoryNavLabel != null) { HistoryNavLabel.FontSize = AndroidDp.ToSp(12, scale); HistoryNavLabel.Tag = "AndroidSp:12"; }
            if (PendingNavLabel != null) { PendingNavLabel.FontSize = AndroidDp.ToSp(12, scale); PendingNavLabel.Tag = "AndroidSp:12"; }
        }

        private void ApplyMenuButtonMetrics()
        {
            // The hamburger is the only entry point to the side menu on a phone.
            // Keep its 40dp hit target and glyph readable even when the global
            // interface scale is reduced; do not let the generic tree scaler shrink it.
            if (MenuButton == null) return;

            // Match Android's compact PopupMenu: light surface, 14sp labels and
            // compact 40dp rows. The category Tag values remain reserved for routing.
            string[] menuKeys = { "Management", "Connections", "Data", "Settings", "Maintenance", "About" };
            foreach (string key in menuKeys)
            {
                var header = FindName("MenuHeader" + key) as Button;
                var group = FindName("MenuGroup" + key) as StackPanel;
                var buttons = new List<Button>();
                if (header != null) buttons.Add(header);
                if (group != null)
                    foreach (var child in group.Children)
                    {
                        var item = child as Button;
                        if (item != null) buttons.Add(item);
                    }
                foreach (var item in buttons)
                {
                    // Always derive menu text from its original Android 14sp
                    // contract; never read back the FontSize from the previous pass.
                    item.FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility);
                    item.Foreground = new SolidColorBrush(Color.FromArgb(255, 33, 33, 33));
                    item.MinHeight = AndroidDp.ToView(40);
                    item.Padding = new Thickness(AndroidDp.ToView(16), 0, AndroidDp.ToView(16), 0);
                    item.HorizontalContentAlignment = HorizontalAlignment.Stretch;
                    item.VerticalContentAlignment = VerticalAlignment.Center;
                }
            }

            double density = AndroidDp.DensityScale > 0 ? AndroidDp.DensityScale : 1.0;
            double buttonSize = 40.0 * density;
            MenuButton.Width = buttonSize;
            MenuButton.Height = buttonSize;
            MenuButton.MinWidth = buttonSize;
            MenuButton.MinHeight = buttonSize;
            // The hamburger is a bundled XAML vector, not a font glyph.
            // Keep the vector drawing at its Android dp size; the 40dp touch target is fixed too.
            var menuGlyph = FindName("MenuGlyph") as Windows.UI.Xaml.Shapes.Path;
            if (menuGlyph != null)
            {
                double glyphSize = 24.0 * density;
                menuGlyph.Width = glyphSize;
                menuGlyph.Height = glyphSize;
            }

            var menuGrid = MenuButton.Parent as Grid;
            if (menuGrid != null && menuGrid.ColumnDefinitions.Count > 0)
                menuGrid.ColumnDefinitions[0].Width = new GridLength(buttonSize);

            // Keep enough header height for the fixed touch target.
            double minHeader = 40.0 * density;
            if (AppBarRow.Height.Value < minHeader)
                AppBarRow.Height = new GridLength(minHeader);
        }

        private void ApplyTextScaleToTree(DependencyObject root)
        {
            ApplyTextScaleToTree(root, true);
        }

        private void DisableSystemTextScaling(DependencyObject root)
        {
            var pending = new Stack<DependencyObject>();
            var visited = new HashSet<DependencyObject>();
            pending.Push(root);
            int visitedCount = 0;

            while (pending.Count > 0 && visitedCount < 5000)
            {
                var current = pending.Pop();
                if (current == null || !visited.Add(current)) continue;
                visitedCount++;

                try
                {
                    var control = current as Control;
                    if (control != null)
                        control.IsTextScaleFactorEnabled = false;

                    var textBlock = current as TextBlock;
                    if (textBlock != null)
                        textBlock.IsTextScaleFactorEnabled = false;

                    var fontIcon = current as FontIcon;
                    if (fontIcon != null)
                        fontIcon.IsTextScaleFactorEnabled = false;
                }
                catch
                {
                    // Ignore controls that are being detached/retemplated.
                }

                int childCount = 0;
                try { childCount = VisualTreeHelper.GetChildrenCount(current); }
                catch { continue; }

                for (int i = childCount - 1; i >= 0; i--)
                {
                    try
                    {
                        var child = VisualTreeHelper.GetChild(current, i);
                        if (child != null) pending.Push(child);
                    }
                    catch { }
                }
            }
        }

        private static bool IsTextBearingFontElement(FrameworkElement element)
        {
            if (element is TextBlock || element is TextBox || element is PasswordBox ||
                element is RichEditBox || element is ComboBox || element is AutoSuggestBox)
                return true;

            // Literal text content uses the owning control's FontSize. Custom
            // visual content (icons, paths, sliders, progress and switches) does not.
            var contentControl = element as ContentControl;
            return contentControl != null && contentControl.Content is string;
        }

        private bool HasTextBearingFontAncestor(FrameworkElement element)
        {
            // UWP templates create internal TextBlocks/ContentPresenters for text
            // controls. Their FontSize is inherited from the owning control. The
            // owner may be scaled either from an explicit AndroidSp tag or from the
            // generic baseline fallback, so descendants must never scale separately.
            DependencyObject current = element;
            int depth = 0;
            while (current != null && depth++ < 32)
            {
                try { current = VisualTreeHelper.GetParent(current); }
                catch { return false; }

                var owner = current as FrameworkElement;
                if (owner != null && IsTextBearingFontElement(owner))
                    return true;
            }
            return false;
        }

        private bool IsSideMenuTextElement(FrameworkElement element)
        {
            // Every text element inside the side menu belongs to a menu row.
            // ApplyMenuButtonMetrics sets the owning Button from the fixed Android
            // 14sp contract; its template TextBlocks inherit that value. Exclude
            // the entire menu subtree so template descendants cannot scale it again.
            DependencyObject current = element;
            int depth = 0;
            while (current != null && depth++ < 32)
            {
                if (Object.ReferenceEquals(current, SideMenu))
                    return true;

                try { current = VisualTreeHelper.GetParent(current); }
                catch { return false; }
            }
            return false;
        }

        private void ApplyTextScaleToTree(DependencyObject root, bool applyDpLayout)
        {
            if (root == null) return;

            // Windows 10 automatically enlarges XAML text when the system
            // "Make text bigger" setting is changed. This app uses Android sp
            // and its own text slider, so disable that automatic scaling for
            // every text-capable element, including descendants of dp-scaled
            // dashboard containers that the geometry pass intentionally skips.
            DisableSystemTextScaling(root);

            // Iterative bounded walk: dynamic UWP templates can be deep and may
            // change while measured. Baselines prevent cumulative scaling on resize.
            // When applyDpLayout is false, this pass is text-only and cannot mutate dp geometry.
            var pending = new Stack<DependencyObject>();
            var visited = new HashSet<DependencyObject>();
            pending.Push(root);
            int visitedCount = 0;
            double layoutScale = AndroidDp.DensityScale;

            while (pending.Count > 0 && visitedCount < 5000)
            {
                var current = pending.Pop();
                if (current == null || !visited.Add(current)) continue;
                visitedCount++;

                var element = current as FrameworkElement;
                // Dashboard controls marked AndroidDpScaled already contain final
                // dp-to-view dimensions. Skip their entire visual subtree to avoid
                // applying the global scale a second time (notably the toggle switch).
                if (applyDpLayout && element != null && Object.Equals(element.Tag, "AndroidDpScaled")) continue;
                if (element != null)
                {
                    try
                    {
                        if (applyDpLayout)
                            ApplyAndroidControlStyle(element);
                        var control = element as Control;
                        if (applyDpLayout)
                        {
                        // Text-only passes must not even seed geometry baselines:
                        // a later dp pass could otherwise treat already-converted
                        // view pixels as raw dp and multiply them by density again.
                        ResponsiveLayoutBaseline layout;
                        if (!_responsiveBaselines.TryGetValue(element, out layout))
                        {
                            layout = new ResponsiveLayoutBaseline(element);
                            _responsiveBaselines.Add(element, layout);
                        }

                        element.Margin = ScaleThickness(layout.Margin, layoutScale);
                        // The side menu is constrained by the live viewport. Its
                        // final width is already in view pixels, so never feed it
                        // through the generic dp baseline scaler.
                        if (Object.ReferenceEquals(element, SideMenu))
                        {
                            double viewportWidth = ActualWidth;
                            if (viewportWidth <= 0 && Window.Current != null)
                                viewportWidth = Window.Current.Bounds.Width;
                            element.Width = Math.Min(280.0 * layoutScale, Math.Max(1.0, viewportWidth) * 0.86);
                        }
                        else
                        {
                            element.Width = ScaleLayoutValue(layout.Width, layoutScale);
                        }
                        element.Height = ScaleLayoutValue(layout.Height, layoutScale);
                        element.MinWidth = ScaleLayoutValue(layout.MinWidth, layoutScale);
                        element.MinHeight = ScaleLayoutValue(layout.MinHeight, layoutScale);
                        element.MaxWidth = ScaleLayoutValue(layout.MaxWidth, layoutScale);
                        element.MaxHeight = ScaleLayoutValue(layout.MaxHeight, layoutScale);

                        if (control != null && layout.Padding.HasValue)
                            control.Padding = ScaleThickness(layout.Padding.Value, layoutScale);
                        var border = element as Border;
                        if (border != null)
                        {
                            if (layout.BorderThickness.HasValue)
                                border.BorderThickness = ScaleThickness(layout.BorderThickness.Value, layoutScale);
                            if (layout.CornerRadius.HasValue)
                            {
                                var radius = layout.CornerRadius.Value;
                                border.CornerRadius = new CornerRadius(
                                    radius.TopLeft * layoutScale, radius.TopRight * layoutScale,
                                    radius.BottomRight * layoutScale, radius.BottomLeft * layoutScale);
                            }
                        }
                        }

                        // Dashboard labels carry their original Android sp value.
                        // Update only FontSize in place; never recreate their cards or
                        // run a second geometry conversion when the text slider moves.
                        string androidSpTag = element.Tag as string;
                        var textBlock = element as TextBlock;
                        double iconDp;
                        if (androidSpTag != null && androidSpTag.StartsWith("AndroidDpIcon:", StringComparison.Ordinal) &&
                            Double.TryParse(androidSpTag.Substring("AndroidDpIcon:".Length), NumberStyles.Any,
                                CultureInfo.InvariantCulture, out iconDp) && iconDp > 0 &&
                            !Double.IsNaN(iconDp) && !Double.IsInfinity(iconDp))
                        {
                            // Standalone glyphs are icons, not text: preserve their Android dp size.
                            if (textBlock != null) textBlock.FontSize = AndroidDp.ToView(iconDp);
                        }
                        else if (IsTextBearingFontElement(element) && !IsSideMenuTextElement(element))
                        {
                            double currentSize = 0;
                            if (androidSpTag != null && androidSpTag.StartsWith("AndroidSp:", StringComparison.Ordinal))
                            {
                                double baseSp;
                                if (Double.TryParse(androidSpTag.Substring("AndroidSp:".Length),
                                    NumberStyles.Any, CultureInfo.InvariantCulture, out baseSp) &&
                                    baseSp > 0 && !Double.IsNaN(baseSp) && !Double.IsInfinity(baseSp))
                                {
                                    double scaledSp = AndroidDp.ToSp(baseSp, _uiScale * AndroidDp.TextScaleCompatibility);
                                    var textControl = element as Control;
                                    if (textControl != null) textControl.FontSize = scaledSp;
                                    else if (textBlock != null) textBlock.FontSize = scaledSp;
                                }
                            }
                            else if (!HasTextBearingFontAncestor(element))
                            {
                                // Only independent text elements may establish a fallback
                                // baseline. Template descendants inherit their tagged
                                // owner's already-scaled FontSize and must remain untouched.
                                var textControl = element as Control;
                                if (textControl != null) currentSize = textControl.FontSize;
                                else if (textBlock != null) currentSize = textBlock.FontSize;

                                if (currentSize > 0 && !Double.IsNaN(currentSize) && !Double.IsInfinity(currentSize))
                                {
                                    FontSizeBaseline baseline;
                                    if (!_textSizeBaselines.TryGetValue(element, out baseline))
                                    {
                                        baseline = new FontSizeBaseline(currentSize);
                                        _textSizeBaselines.Add(element, baseline);
                                    }

                                    double scaled = AndroidDp.ToSp(baseline.Value, _uiScale * AndroidDp.TextScaleCompatibility);
                                    if (Math.Abs(currentSize - scaled) > 0.01)
                                    {
                                        if (textControl != null) textControl.FontSize = scaled;
                                        else if (textBlock != null) textBlock.FontSize = scaled;
                                    }
                                }
                            }
                        }
                    }
                    catch
                    {
                        // A templated control may become unavailable while the
                        // page is rebuilding. Skip that element, not the page.
                    }
                }

                var grid = current as Grid;
                if (applyDpLayout && grid != null)
                {
                    // The page root's header/content/navigation rows are already
                    // assigned final Android formula results in MainPage_SizeChanged.
                    // Other grids contain authored dp tracks and are scaled here.
                    bool isPageRootGrid = Object.ReferenceEquals(grid, this.Content as Grid);
                    if (!isPageRootGrid)
                    {
                        foreach (var row in grid.RowDefinitions)
                        {
                            GridLengthBaseline baseline;
                            if (!_rowLengthBaselines.TryGetValue(row, out baseline))
                            {
                                baseline = new GridLengthBaseline(row.Height);
                                _rowLengthBaselines.Add(row, baseline);
                            }
                            row.Height = ScaleGridLength(baseline.Value, layoutScale);
                        }
                        foreach (var column in grid.ColumnDefinitions)
                        {
                            // MenuColumn is controlled by the live page width.
                            // It was previously assigned AndroidDp.ToView(280)
                            // before this pass, then mistaken for a dp baseline
                            // and multiplied by density a second time.
                            if (Object.ReferenceEquals(column, MenuColumn))
                            {
                                double viewportWidth = ActualWidth;
                                if (viewportWidth <= 0 && Window.Current != null)
                                    viewportWidth = Window.Current.Bounds.Width;
                                bool wideLayout = viewportWidth >= 720.0 * layoutScale;
                                column.Width = new GridLength(wideLayout ? 280.0 * layoutScale : 0.0);
                                continue;
                            }

                            GridLengthBaseline baseline;
                            if (!_columnLengthBaselines.TryGetValue(column, out baseline))
                            {
                                baseline = new GridLengthBaseline(column.Width);
                                _columnLengthBaselines.Add(column, baseline);
                            }
                            column.Width = ScaleGridLength(baseline.Value, layoutScale);
                        }
                    }
                }

                int childCount = 0;
                try { childCount = VisualTreeHelper.GetChildrenCount(current); }
                catch { continue; }

                for (int i = childCount - 1; i >= 0; i--)
                {
                    try
                    {
                        var child = VisualTreeHelper.GetChild(current, i);
                        if (child != null) pending.Push(child);
                    }
                    catch { }
                }
            }
        }

        private async Task<ContentDialogResult> ShowAndroidDialogAsync(ContentDialog dialog)
        {
            if (dialog == null) return ContentDialogResult.None;

            // ContentDialog is hosted in a separate popup visual tree and does not
            // inherit MainPage.RequestedTheme. On desktop it can therefore fall back
            // to the Windows system theme (often Light) while its content uses the
            // app's dark surfaces, producing dark text on dark backgrounds.
            // Make the app theme explicit for every dialog unless a caller
            // deliberately requested Light (for example, the README viewer).
            if (dialog.RequestedTheme == ElementTheme.Default)
                dialog.RequestedTheme = ElementTheme.Dark;

            // App.xaml defines a custom implicit Button template for the page.
            // ContentDialog creates its own internal action buttons; applying that
            // page template to framework-owned popup buttons can fail on Windows
            // 10 Mobile. Override it locally with an untemplated style so the
            // platform keeps its native ContentDialog button template.
            var dialogButtonStyle = new Style { TargetType = typeof(Button) };
            dialogButtonStyle.Setters.Add(new Setter(Control.FontFamilyProperty, new FontFamily("Segoe UI")));
            dialogButtonStyle.Setters.Add(new Setter(Control.FontSizeProperty, 14.0));
            // This local style replaces App.xaml Button style inside the popup.
            // Match the explicit dialog theme so text stays readable on both
            // the app dark surface and the light README document.
            Color dialogButtonTextColor = dialog.RequestedTheme == ElementTheme.Light
                ? Color.FromArgb(255, 32, 32, 32)
                : Color.FromArgb(255, 244, 244, 244);
            dialogButtonStyle.Setters.Add(new Setter(Control.ForegroundProperty,
                new SolidColorBrush(dialogButtonTextColor)));
            dialogButtonStyle.Setters.Add(new Setter(FrameworkElement.TagProperty, "AndroidSp:14"));
            dialog.Resources[typeof(Button)] = dialogButtonStyle;

            // Size content-heavy dialogs against the actual app viewport on both
            // Windows desktop and Windows 10 Mobile. Window.Bounds is in XAML
            // view pixels; convert to the immutable Android dp coordinate system.
            var bounds = Window.Current.Bounds;
            double densityScale = AndroidDp.DensityScale > 0 ? AndroidDp.DensityScale : 1.0;
            double viewportWidthDp = Math.Max(1, bounds.Width) / densityScale;
            double viewportHeightDp = Math.Max(1, bounds.Height) / densityScale;
            bool desktopViewport = viewportWidthDp >= 900;
            double sideGutterDp = desktopViewport ? 64 : 32;
            double maxDialogWidthDp = desktopViewport ? 960 : 560;
            double allowedDialogWidthDp = Math.Max(1,
                Math.Min(maxDialogWidthDp, viewportWidthDp - sideGutterDp));
            
            // Simple text confirmations retain their natural compact width.
            // Forms, scrollable content and custom panels must fit every viewport.
            var contentRoot = dialog.Content as FrameworkElement;
            bool contentHeavy = dialog.FullSizeDesired ||
                contentRoot is Panel || contentRoot is ScrollViewer || contentRoot is Border;
            dialog.MaxWidth = allowedDialogWidthDp;
            dialog.MaxHeight = Math.Max(120, viewportHeightDp - 64);
            if (contentHeavy)
            {
                dialog.Width = allowedDialogWidthDp;
                dialog.MinWidth = 0;
                if (contentRoot != null)
                {
                    contentRoot.HorizontalAlignment = HorizontalAlignment.Stretch;
                    // A fixed root width defeats the dialog's responsive width.
                    contentRoot.Width = Double.NaN;
                    contentRoot.MaxWidth = Math.Max(1, allowedDialogWidthDp - 32);

                    // On Windows 10 Mobile the ContentDialog's own presenter does
                    // not reliably constrain tall StackPanel/Grid content. Put the
                    // complete form/list inside a viewport-sized scroll host so
                    // controls remain inside the dialog and the user can reach
                    // everything by scrolling. Existing inner ScrollViewers remain
                    // intact for independently scrolling sections.
                    // Some dialogs (notably the scenario editor) already
                    // provide their own ScrollViewer inside a Border. Do not nest
                    // a second ScrollViewer around that host: nested popup scrolling
                    // prevents the ContentDialog from opening reliably on Mobile.
                    var contentBorder = contentRoot as Border;
                    bool hasExistingScrollHost = contentRoot is ScrollViewer ||
                        (contentBorder != null && contentBorder.Child is ScrollViewer);
                    if (!hasExistingScrollHost)
                    {
                        var contentViewport = new ScrollViewer
                        {
                            Content = contentRoot,
                            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                            HorizontalAlignment = HorizontalAlignment.Stretch,
                            MaxHeight = Math.Max(120,
                                Math.Min(760, viewportHeightDp * 0.68))
                        };
                        dialog.Content = contentViewport;
                    }
                }
            }

            // ContentDialogs live in a separate popup tree, not under MainPage.
            // Bound every scrollable region to the viewport height, including
            // phone layouts; previously this was applied only on desktop.
            dialog.Opened += (sender, args) =>
            {
                var pending = new Stack<DependencyObject>();
                var visited = new HashSet<DependencyObject>();
                pending.Push(dialog);
                while (pending.Count > 0 && visited.Count < 5000)
                {
                    var current = pending.Pop();
                    if (current == null || !visited.Add(current)) continue;
                    var scroll = current as ScrollViewer;
                    if (scroll != null)
                    {
                        // Reserve space for the title, action buttons and popup margins.
                        double usableHeightDp = Math.Max(120,
                            Math.Min(760, viewportHeightDp * 0.68));
                        if (!Double.IsNaN(scroll.Height) && scroll.Height > 0)
                            scroll.Height = Math.Min(scroll.Height, usableHeightDp);
                        scroll.MaxHeight = Double.IsNaN(scroll.MaxHeight) || scroll.MaxHeight <= 0
                            ? usableHeightDp
                            : Math.Min(scroll.MaxHeight, usableHeightDp);
                        scroll.HorizontalAlignment = HorizontalAlignment.Stretch;
                    }
                    int count;
                    try { count = VisualTreeHelper.GetChildrenCount(current); }
                    catch { continue; }
                    for (int i = 0; i < count; i++)
                    {
                        try
                        {
                            var child = VisualTreeHelper.GetChild(current, i);
                            if (child != null) pending.Push(child);
                        }
                        catch { }
                    }
                }
                ApplyTextScaleToTree(dialog);
            };
            return await dialog.ShowAsync();
        }

        private async void ConnectionIndicator_Tapped(object sender, TappedRoutedEventArgs e)
        {
            bool sent = await _mqtt.SendHelloAsync();
            StatusText.Text = sent
                ? "HELLO отправлен."
                : "MQTT не подключено — HELLO не отправлен.";
        }

        private void SetLastUpdatedVisibility(bool enabled)
        {
            _dashboardRenderer.ShowLastUpdated = enabled;
            ApplicationData.Current.LocalSettings.Values["show_last_updated"] = enabled;
            if (enabled) _dashboardAgeRefreshTimer.Start();
            else _dashboardAgeRefreshTimer.Stop();
            if (PageTitle.Text == "Главная") _dashboardRenderer.Render();
            ApplyTextScaleToTree(DashboardHost);
            StatusText.Text = enabled
                ? "Показано время последнего обновления элементов."
                : "Время последнего обновления скрыто.";
        }

        private void ToggleLastUpdated_Click(object sender, RoutedEventArgs e)
        {
            SetLastUpdatedVisibility(!_dashboardRenderer.ShowLastUpdated);
        }

        private async void InfoButton_Click(object sender, RoutedEventArgs e)
        {
            var version = Windows.ApplicationModel.Package.Current.Id.Version;
            string versionText = version.Major + "." + version.Minor + "." +
                version.Build + "." + version.Revision;

            var details = new StackPanel();
            var appName = new TextBlock {
                Text = "ESP32-AI-Control",
                Margin = new Thickness(0, 0, 0, 8),
                FontSize = AndroidDp.ToSp(18, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:18",
                FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
                TextWrapping = TextWrapping.Wrap
            };
            details.Children.Add(appName);

            var divider = new Border {
                Height = 1,
                Background = new SolidColorBrush(Color.FromArgb(255, 72, 72, 72)),
                Margin = new Thickness(0, 2, 0, 2)
            };
            details.Children.Add(divider);

            var versionLabel = new TextBlock {
                Text = "Версия пакета: " + versionText,
                Margin = new Thickness(0, 0, 0, 8),
                FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 220, 220, 220)),
                TextWrapping = TextWrapping.Wrap
            };
            details.Children.Add(versionLabel);

            var platformLabel = new TextBlock {
                Text = "Платформа: Windows 10 Mobile",
                Margin = new Thickness(0, 0, 0, 8),
                FontSize = AndroidDp.ToSp(14, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:14",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 185, 185, 193)),
                TextWrapping = TextWrapping.Wrap
            };
            details.Children.Add(platformLabel);

            var compatibilityLabel = new TextBlock {
                Text = "Минимальная версия Windows: 10.0.10586.0",
                FontSize = AndroidDp.ToSp(13, _uiScale * AndroidDp.TextScaleCompatibility), Tag = "AndroidSp:13",
                Foreground = new SolidColorBrush(Color.FromArgb(255, 185, 185, 193)),
                TextWrapping = TextWrapping.Wrap
            };
            details.Children.Add(compatibilityLabel);

            var dialog = new ContentDialog
            {
                Title = "Информация о приложении",
                Content = details,
                PrimaryButtonText = "Закрыть"};
            await ShowAndroidDialogAsync(dialog);
        }
    }
}

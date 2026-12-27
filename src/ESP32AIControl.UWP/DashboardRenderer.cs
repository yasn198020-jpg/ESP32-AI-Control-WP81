using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Windows.UI;
using Windows.UI.Xaml;
using Windows.UI.Xaml.Controls;
using Windows.UI.Xaml.Media;
using Windows.UI.Xaml.Shapes;
using Windows.UI.Xaml.Input;
using Windows.UI.Xaml.Controls.Primitives;
using Newtonsoft.Json.Linq;

namespace ESP32AIControl.UWP
{
    // Renders Android's page-based dashboard from a device/widget snapshot.
    // Sending commands is exposed as an event so MQTT transport can be attached independently.
    public sealed class DashboardRenderer
    {
        private readonly StackPanel _host;
        private readonly StackPanel _tabsHost;
        private readonly DashboardSnapshot _snapshot;
        private readonly Action<string> _selectPage;
        private readonly Action<DeviceModel, WidgetModel, string> _send;
        private readonly Action<DeviceModel, WidgetModel> _train;
        private readonly Func<string, string, long, Task<IList<HistoryPoint>>> _loadHistory;
        private readonly Action _applyLayout;
        private readonly Func<ContentDialog, Task<ContentDialogResult>> _showDialog;
        private readonly HashSet<string> _historyLoads = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, IList<HistoryPoint>> _historyCache = new Dictionary<string, IList<HistoryPoint>>(StringComparer.Ordinal);
        private readonly Dictionary<string, DateTimeOffset> _historyCacheTimes = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        private readonly Dictionary<string, StackPanel> _historyPendingPanels = new Dictionary<string, StackPanel>(StringComparer.Ordinal);
        private string _activePage;
        private bool _showLastUpdated;
        private readonly List<Tuple<TextBlock, long>> _dashboardAgeLabels =
            new List<Tuple<TextBlock, long>>();
        private readonly Dictionary<string, string> _inputDrafts = new Dictionary<string, string>();
        // Keep unchanged dashboard rows alive across MQTT snapshots. This mirrors
        // Android's row-only refresh and preserves neighboring controls and focus.
        private readonly Dictionary<string, Border> _renderedWidgetRows = new Dictionary<string, Border>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _renderedWidgetSignatures = new Dictionary<string, string>(StringComparer.Ordinal);
        private List<string> _renderedWidgetOrder = new List<string>();
        private string _renderedPageTabsSignature = "";
        public bool ShowLastUpdated { get { return _showLastUpdated; } set { _showLastUpdated = value; } }
        // UWP layout dimensions are already effective pixels (the OS applies display
        // scaling). Keep this width in the same coordinate system as Android dp.
        public double AvailableWidth { get; set; }
        // Conversion factor from Android dp to UWP view pixels. AvailableWidth is in view pixels.
        public double LayoutScale { get; set; } = 1.0;
        public double FontScale { get; set; } = AndroidDp.TextScaleCompatibility;
        // Widget dimensions and spacing are authored in Android dp.
        // MainPage's baseline pass converts them once; keep this helper neutral to
        // prevent the dashboard from receiving the density/user scale twice.
        // Non-canvas layout is converted once by MainPage's Android dp tree pass.
        // Canvas drawing coordinates are converted locally with LayoutScale.
        private double Scaled(double value) { return value; }
        private static readonly Brush Primary = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255));
        private static readonly Brush Muted = new SolidColorBrush(Color.FromArgb(255, 176, 176, 176));
        private static readonly Brush Accent = new SolidColorBrush(Color.FromArgb(255, 208, 188, 255));
        private static readonly Brush Card = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43));
        private static readonly Brush Panel = new SolidColorBrush(Color.FromArgb(255, 43, 43, 43));

        public DashboardRenderer(StackPanel tabsHost, StackPanel host, DashboardSnapshot snapshot,
            Action<string> selectPage, Action<DeviceModel, WidgetModel, string> send,
            Action<DeviceModel, WidgetModel> train = null,
            Func<string, string, long, Task<IList<HistoryPoint>>> loadHistory = null,
            Action applyLayout = null,
            Func<ContentDialog, Task<ContentDialogResult>> showDialog = null)
        {
            _tabsHost = tabsHost; _host = host; _snapshot = snapshot; _selectPage = selectPage;
            _send = send; _train = train; _loadHistory = loadHistory; _applyLayout = applyLayout; _showDialog = showDialog;
        }

        public string ActivePage { get { return _activePage; } set { _activePage = value; } }

        private async Task<ContentDialogResult> ShowDialogAsync(ContentDialog dialog)
        {
            if (_showDialog != null) return await _showDialog(dialog);
            return await dialog.ShowAsync();
        }

        public void RefreshLastUpdatedAges()
        {
            if (!_showLastUpdated) return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            foreach (var item in _dashboardAgeLabels)
            {
                if (item.Item1 == null) continue;
                long seconds = Math.Max(0, (now - item.Item2) / 1000);
                string ageText = seconds < 60
                    ? Math.Max(1, seconds) + " сек назад"
                    : seconds < 3600 ? (seconds / 60) + " мин назад"
                    : seconds < 86400 ? (seconds / 3600) + " ч назад"
                    : (seconds / 86400) + " дн назад";
                item.Item1.Text = "обновлено " + ageText;
            }
        }

        public void Render()
        {
            _dashboardAgeLabels.Clear();
            var devices = _snapshot.Devices.ToList();
            if (devices.Count == 0)
            {
                _host.Children.Clear();
                _tabsHost.Children.Clear();
                _renderedPageTabsSignature = "";
                _renderedWidgetRows.Clear();
                _renderedWidgetSignatures.Clear();
                _renderedWidgetOrder.Clear();
                _host.Children.Add(Text("Нет конфигурации. Подключитесь к MQTT и нажмите HELLO.", 16, Primary, true));
                return;
            }

            var pages = devices.SelectMany(d => d.Widgets)
                .Select(w => (w.Page ?? "").Trim()).Where(p => p.Length > 0)
                .Distinct(StringComparer.Ordinal).ToList();
            if (String.IsNullOrEmpty(_activePage) || !pages.Contains(_activePage))
                _activePage = pages.FirstOrDefault() ?? "";

            string pageTabsSignature = String.Join("\u001f", pages) + "\u001e" + _activePage +
                "\u001e" + LayoutScale.ToString("R", CultureInfo.InvariantCulture) +
                "\u001e" + FontScale.ToString("R", CultureInfo.InvariantCulture);
            if (!String.Equals(_renderedPageTabsSignature, pageTabsSignature, StringComparison.Ordinal))
            {
                _tabsHost.Children.Clear();
                if (pages.Count > 0)
                {
                var tabs = new ScrollViewer { HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
                    VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, HorizontalScrollMode = ScrollMode.Enabled,
                    VerticalScrollMode = ScrollMode.Disabled, Margin = new Thickness(0) };
                var row = new StackPanel {
                    Orientation = Orientation.Horizontal,
                    Margin = new Thickness(0, Scaled(4), 0, Scaled(4))
                };
                foreach (var page in pages)
                {
                    var selected = page == _activePage;
                    var hasGear = page.Contains("⚙") || page.Contains("⚙️") || page.Contains("⚙︎");
                    var displayPage = page.Replace("⚙️", "").Replace("⚙︎", "").Replace("⚙", "").Trim();
                    var pageContent = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
                    if (hasGear)
                    {
                        pageContent.Children.Add(new TextBlock {
                            Text = "⚙️",
                            Foreground = Primary,
                            FontSize = AndroidDp.ToSp(18, FontScale), Tag = "AndroidSp:18",
                            VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(0, 0, Scaled(6), 0)
                        });
                    }
                    pageContent.Children.Add(new TextBlock {
                        Text = String.IsNullOrWhiteSpace(displayPage) ? page : displayPage,
                        Foreground = new SolidColorBrush(Color.FromArgb(255, 255, 255, 255)),
                        FontSize = AndroidDp.ToSp(14, FontScale), Tag = "AndroidSp:14",
                        VerticalAlignment = VerticalAlignment.Center
                    });
                    var button = new Button {
                        Content = new Border {
                            Background = new SolidColorBrush(selected
                                ? Color.FromArgb(255, 98, 98, 98)
                                : Color.FromArgb(255, 48, 48, 48)),
                            CornerRadius = new CornerRadius(10),
                            Padding = new Thickness(Scaled(16), Scaled(12), Scaled(16), Scaled(12)),
                            Child = pageContent
                        },
                        Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                        Foreground = Primary,
                        Padding = new Thickness(0),
                        BorderThickness = new Thickness(0),
                        MinHeight = 0, MinWidth = 0
                    };
                    var pageCopy = page;
                    button.Margin = new Thickness(0, 0, Scaled(4), 0);
                    button.Click += (s, e) => { _activePage = pageCopy; _selectPage(pageCopy); Render(); };
                    row.Children.Add(button);
                }
                tabs.Content = row;
                _tabsHost.Children.Add(tabs);
                }
                _renderedPageTabsSignature = pageTabsSignature;
            }

            var entries = devices.SelectMany(d => d.Widgets.Select(w => new { Device = d, Widget = w }))
                .Where(x => x.Widget.EffectiveDefinition != "nil" && !String.IsNullOrWhiteSpace(x.Widget.Page)
                    && x.Widget.Page.Trim() == _activePage)
                .OrderBy(x => x.Widget.Order).ThenBy(x => x.Widget.Title).ThenBy(x => x.Device.Id)
                .ToList();

            var currentOrder = entries.Select(entry => (entry.Device.Id ?? "") + "\u001f" + (entry.Widget.Id ?? "")).ToList();
            bool structureChanged = !_renderedWidgetOrder.SequenceEqual(currentOrder, StringComparer.Ordinal);
            if (structureChanged)
            {
                _host.Children.Clear();
                _renderedWidgetRows.Clear();
                _renderedWidgetSignatures.Clear();
                _renderedWidgetOrder = currentOrder;
            }
            if (entries.Count == 0)
            {
                if (_renderedWidgetRows.Count == 0) _host.Children.Clear();
                return;
            }

            foreach (var entry in entries)
            {
                var widget = entry.Widget;
                var definition = widget.EffectiveDefinition;
                string rowKey = (entry.Device.Id ?? "") + "\u001f" + (widget.Id ?? "");
                string rowSignature = String.Join("\u001e", new[]
                {
                    widget.Title ?? "", widget.Type ?? "", widget.DefinitionName ?? "",
                    widget.Value ?? "", widget.Unit ?? "", widget.Page ?? "", widget.ConfigJson ?? "",
                    widget.CommandState ?? "", widget.CommandId ?? "", widget.ExpectedCommandValue ?? "",
                    widget.StatusInfo ?? "", widget.StatusColor ?? "", widget.StatusTopic ?? "",
                    widget.LastUpdatedUnixMs.ToString(CultureInfo.InvariantCulture),
                    entry.Device.Online ? "1" : "0",
                    _showLastUpdated ? "show-age" : "hide-age",
                    LayoutScale.ToString("R", CultureInfo.InvariantCulture),
                    FontScale.ToString("R", CultureInfo.InvariantCulture),
                    AvailableWidth.ToString("R", CultureInfo.InvariantCulture)
                });
                Border retainedRow;
                string retainedSignature;
                if (_renderedWidgetRows.TryGetValue(rowKey, out retainedRow) &&
                    _renderedWidgetSignatures.TryGetValue(rowKey, out retainedSignature) &&
                    String.Equals(retainedSignature, rowSignature, StringComparison.Ordinal))
                {
                    var retainedBody = retainedRow.Child as StackPanel;
                    if (retainedBody != null)
                    {
                        var retainedAge = retainedBody.Children.OfType<TextBlock>()
                            .FirstOrDefault(item => String.Equals(Convert.ToString(item.Tag), "DashboardAge", StringComparison.Ordinal));
                        if (retainedAge != null && widget.LastUpdatedUnixMs > 0)
                            _dashboardAgeLabels.Add(Tuple.Create(retainedAge, widget.LastUpdatedUnixMs));
                    }
                    continue;
                }
                // Android dashboard uses flat widget rows separated by a thin divider,
                // not elevated cards. Keep the same full-width rhythm on the WP10 screen.
                var card = new Border { IsHoldingEnabled = true, Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)), CornerRadius = new CornerRadius(0),
                    BorderBrush = new SolidColorBrush(Color.FromArgb(255, 51, 51, 51)),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Margin = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0) };
                var body = new StackPanel();
                card.Child = body;
                bool trainable = String.Equals(widget.Type, "TOGGLE", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(widget.Type, "BUTTON", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(widget.Type, "VALUE", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(widget.Type, "STATUS", StringComparison.OrdinalIgnoreCase);
                if (trainable && _train != null)
                {
                    card.Holding += (sender, args) =>
                    {
                        if (args.HoldingState == Windows.UI.Input.HoldingState.Started)
                        {
                            args.Handled = true;
                            _train(entry.Device, widget);
                        }
                    };

                }
                if (definition == "toggle")
                {
                    var row = WidgetControlRow(widget.Title);
                    // Draw an Android Material-style switch instead of the native
                    // Windows toggle track so the dashboard matches app-kitkat.
                    var toggle = new ToggleButton {
                        // Geometry remains in Android dp and is converted once by the shared page layout pass.
                        // the page-wide baseline scaler must not shrink it a second time.
                        
                        IsChecked = IsOn(widget.Value),
                        Width = Scaled(52), Height = Scaled(32),
                        Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(0),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var toggleVisual = new Grid { Width = Scaled(52), Height = Scaled(32) };
                    var toggleTrack = new Border {
                        Width = Scaled(36), Height = Scaled(20), CornerRadius = new CornerRadius(10),
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var toggleThumb = new Ellipse {
                        Width = Scaled(16), Height = Scaled(16),
                        VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(Scaled(10), 0, 0, 0)
                    };
                    Action<bool> paintToggle = isOn => {
                        toggleTrack.Background = new SolidColorBrush(isOn
                            ? Color.FromArgb(255, 98, 91, 113)
                            : Color.FromArgb(255, 73, 69, 79));
                        toggleThumb.Fill = new SolidColorBrush(isOn
                            ? Color.FromArgb(255, 208, 188, 255)
                            : Color.FromArgb(255, 147, 143, 153));
                        toggleTrack.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 147, 143, 153));
                        toggleTrack.BorderThickness = isOn ? new Thickness(0) : new Thickness(2);
                        toggleThumb.Width = isOn ? Scaled(24) : Scaled(16);
                        toggleThumb.Height = isOn ? Scaled(24) : Scaled(16);
                        toggleThumb.HorizontalAlignment = isOn ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                        toggleThumb.Margin = isOn
                            ? new Thickness(0, 0, Scaled(6), 0)
                            : new Thickness(Scaled(10), 0, 0, 0);
                    };
                    paintToggle(toggle.IsChecked == true);
                    toggleVisual.Children.Add(toggleTrack);
                    toggleVisual.Children.Add(toggleThumb);
                    toggle.Content = toggleVisual;
                    toggle.Checked += (s, e) => {
                        paintToggle(true);
                        _send(entry.Device, widget, "1");
                    };
                    toggle.Unchecked += (s, e) => {
                        paintToggle(false);
                        _send(entry.Device, widget, "0");
                    };
                    Grid.SetColumn(toggle, 2);
                    row.Children.Add(toggle); body.Children.Add(row);
                }
                else if (definition == "button" || definition == "vbtn" || definition == "btn")
                {
                    var row = WidgetControlRow(widget.Title);
                    var button = ActionButton("Нажать");
                    button.Click += (s, e) => _send(entry.Device, widget, "1");
                    Grid.SetColumn(button, 2); row.Children.Add(button); body.Children.Add(row);
                }
                else if (definition == "range" || definition == "rangeservo")
                {
                    var min = widget.ConfigNumber("min", 0);
                    var max = Math.Max(min + 1, widget.ConfigNumber("max", definition == "rangeservo" ? 180 : 100));
                    var factor = widget.ConfigNumber("k", 1);
                    if (factor == 0) factor = 1;
                    double raw;
                    if (!Double.TryParse((widget.Value ?? "").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out raw))
                        raw = min;
                    var initial = Math.Max(min, Math.Min(max, raw * factor));
                    var valueText = Text(Format(initial) + widget.Unit, 16, Primary, true);
                    var rangeHeader = new Grid { Margin = new Thickness(Scaled(16), Scaled(8), Scaled(16), 0) };
                    rangeHeader.ColumnDefinitions.Add(new ColumnDefinition());
                    rangeHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    rangeHeader.Children.Add(Text(widget.Title, 17, Primary, false));
                    Grid.SetColumn(valueText, 1);
                    rangeHeader.Children.Add(valueText);
                    body.Children.Add(rangeHeader);
                    double currentValue = initial;
                    var sliderCanvas = new Canvas { Height = 48 * LayoutScale, MinHeight = 48 * LayoutScale,
                        Tag = "AndroidDpScaled", Margin = new Thickness(16 * LayoutScale, 0, 16 * LayoutScale, 0),
                        HorizontalAlignment = HorizontalAlignment.Stretch };
                    Action<double> paintSlider = v =>
                    {
                        sliderCanvas.Children.Clear();
                        double width = Math.Max(1, sliderCanvas.ActualWidth);
                        double scale = LayoutScale > 0 ? LayoutScale : 1.0;
                        double left = 10 * scale, right = Math.Max(left + 1, width - 10 * scale);
                        double y = Math.Max(1, sliderCanvas.ActualHeight) / 2.0;
                        double fraction = Math.Max(0, Math.Min(1, (v - min) / (max - min)));
                        double thumbX = left + (right - left) * fraction;
                        var track = new Border { Width = right - left, Height = 4 * scale,
                            Background = new SolidColorBrush(Color.FromArgb(255, 85, 85, 85)),
                            CornerRadius = new CornerRadius(2) };
                        Canvas.SetLeft(track, left); Canvas.SetTop(track, y - 2 * scale);
                        sliderCanvas.Children.Add(track);
                        var active = new Border { Width = Math.Max(0, thumbX - left), Height = 4 * scale,
                            Background = Accent, CornerRadius = new CornerRadius(2) };
                        Canvas.SetLeft(active, left); Canvas.SetTop(active, y - 2 * scale);
                        sliderCanvas.Children.Add(active);
                        var thumb = new Ellipse { Width = 20 * scale, Height = 20 * scale,
                            Fill = Accent };
                        Canvas.SetLeft(thumb, thumbX - 10 * scale); Canvas.SetTop(thumb, y - 10 * scale);
                        sliderCanvas.Children.Add(thumb);
                    };
                    Action<double> updateSlider = x =>
                    {
                        double width = Math.Max(1, sliderCanvas.ActualWidth);
                        double scale = LayoutScale > 0 ? LayoutScale : 1.0;
                        double fraction = Math.Max(0, Math.Min(1, (x - 10 * scale) / Math.Max(1, width - 20 * scale)));
                        currentValue = min + fraction * (max - min);
                        valueText.Text = Format(currentValue) + widget.Unit;
                        paintSlider(currentValue);
                    };
                    sliderCanvas.SizeChanged += (s, e) => paintSlider(currentValue);
                    sliderCanvas.PointerPressed += (s, e) =>
                    {
                        sliderCanvas.CapturePointer(e.Pointer);
                        updateSlider(e.GetCurrentPoint(sliderCanvas).Position.X);
                    };
                    sliderCanvas.PointerMoved += (s, e) =>
                    {
                        if (e.Pointer.IsInContact) updateSlider(e.GetCurrentPoint(sliderCanvas).Position.X);
                    };
                    sliderCanvas.PointerReleased += (s, e) =>
                    {
                        updateSlider(e.GetCurrentPoint(sliderCanvas).Position.X);
                        sliderCanvas.ReleasePointerCapture(e.Pointer);
                        _send(entry.Device, widget, Format(currentValue / factor));
                    };
                    sliderCanvas.PointerCanceled += (s, e) =>
                    {
                        // Android ACTION_CANCEL releases the gesture without sending a value.
                        sliderCanvas.ReleasePointerCapture(e.Pointer);
                    };
                    body.Children.Add(sliderCanvas);
                    var rangeText = Text("Диапазон " + Format(min) + " … " + Format(max) +
                        (Math.Abs(factor - 1.0) > 0.000001 ? "  •  коэффициент " + Format(factor) : ""), 12, Muted, false);
                    rangeText.Margin = new Thickness(Scaled(16), 0, Scaled(16), Scaled(8));
                    body.Children.Add(rangeText);
                }
                else if (definition == "select")
                {
                    var selectColumn = new StackPanel { Margin = new Thickness(Scaled(16), Scaled(7), Scaled(16), Scaled(7)) };
                    selectColumn.Children.Add(Text(widget.Title, 17, Primary, false));
                    selectColumn.Children.Add(new Border { Height = 4 * LayoutScale, Tag = "AndroidDpScaled" });
                    var config = widget.ReadConfig();
                    var options = ReadOptions(config);
                    if (options.Count == 0) { options.Add("Выключен"); options.Add("Включен"); }
                    int selected; if (!Int32.TryParse(widget.Value, out selected)) selected = (int)widget.ConfigNumber("status", 0);
                    selected = Math.Max(0, Math.Min(options.Count - 1, selected));
                    var selectedLabel = new TextBlock { Text = options[selected], FontSize = AndroidDp.ToSp(14, FontScale), Tag = "AndroidSp:14", Foreground = Primary, VerticalAlignment = VerticalAlignment.Center,
                        HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center };
                    // Android's selector button centers the selected option text;
                    // the native PopupMenu supplies the affordance, not an extra chevron.
                    var selectButton = new Button {
                        HorizontalAlignment = HorizontalAlignment.Stretch,
                        HorizontalContentAlignment = HorizontalAlignment.Stretch,
                        MinHeight = 40, Padding = new Thickness(0),
                        Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                        BorderThickness = new Thickness(0),
                        Content = new Border {
                            CornerRadius = new CornerRadius(20),
                            Background = new SolidColorBrush(Color.FromArgb(255, 32, 32, 32)),
                            BorderBrush = new SolidColorBrush(Color.FromArgb(255, 147, 143, 153)),
                            BorderThickness = new Thickness(1),
                            Padding = new Thickness(16, 8, 16, 8),
                            Child = selectedLabel
                        }
                    };
                    var optionsPanel = new StackPanel { Background = Card, MinWidth = 160 };
                    var optionFlyout = new Flyout { Content = optionsPanel, Placement = FlyoutPlacementMode.Bottom };
                    for (int optionIndex = 0; optionIndex < options.Count; optionIndex++)
                    {
                        int capturedIndex = optionIndex;
                        var optionButton = new Button { Content = options[optionIndex],
                            HorizontalContentAlignment = HorizontalAlignment.Left,
                            Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                            Foreground = Primary, BorderThickness = new Thickness(0),
                            FontSize = AndroidDp.ToSp(14, FontScale), Tag = "AndroidSp:14",
                            Padding = new Thickness(16, 8, 16, 8), MinHeight = 40,
                            HorizontalAlignment = HorizontalAlignment.Stretch };
                        optionButton.Click += (s, e) =>
                        {
                            selectedLabel.Text = options[capturedIndex];
                            optionFlyout.Hide();
                            _send(entry.Device, widget, capturedIndex.ToString(CultureInfo.InvariantCulture));
                        };
                        optionsPanel.Children.Add(optionButton);
                    }
                    selectButton.Click += (s, e) => optionFlyout.ShowAt(selectButton);
                    selectColumn.Children.Add(selectButton);
                    body.Children.Add(selectColumn);
                }
                else if (definition == "inputdate" || definition == "inputtm")
                {
                    var row = new Grid { Margin = new Thickness(Scaled(16), Scaled(6), Scaled(16), Scaled(6)) };
                    row.ColumnDefinitions.Add(new ColumnDefinition());
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var draftKey = entry.Device.Id + "/" + widget.Id;
                    string draft;
                    _inputDrafts.TryGetValue(draftKey, out draft);
                    if (draft != null && draft == (widget.Value ?? ""))
                    {
                        _inputDrafts.Remove(draftKey);
                        draft = null;
                    }

                    var dateTimeInput = new TextBox {
                        Name = "AndroidWidgetInput",
                        Text = draft ?? (widget.Value ?? ""),
                        PlaceholderText = widget.Title,
                        FontSize = AndroidDp.ToSp(16, FontScale), Tag = "AndroidSp:16",
                        Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                        Foreground = Primary,
                        BorderThickness = new Thickness(0),
                        Padding = new Thickness(16, 0, 16, 0),
                        MinHeight = 56,
                        VerticalContentAlignment = VerticalAlignment.Center
                    };
                    var fieldBorder = new Border {
                        Height = 56,
                        CornerRadius = new CornerRadius(4),
                        BorderBrush = new SolidColorBrush(Color.FromArgb(255, 147, 143, 153)),
                        BorderThickness = new Thickness(1),
                        Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0))
                    };
                    var fieldContent = new Grid();
                    var floatingLabel = new Border {
                        Background = Card,
                        Padding = new Thickness(4, 0, 4, 0),
                        HorizontalAlignment = HorizontalAlignment.Left,
                        VerticalAlignment = VerticalAlignment.Top,
                        Margin = new Thickness(12, -8, 0, 0),
                        Visibility = Visibility.Collapsed,
                        IsHitTestVisible = false,
                        Child = new TextBlock {
                            Text = widget.Title,
                            FontSize = AndroidDp.ToSp(12, FontScale), Tag = "AndroidSp:12",
                            Foreground = Muted
                        }
                    };
                    bool validationError = false;
                    Action updateFloatingLabel = () =>
                    {
                        bool showLabel = dateTimeInput.FocusState != Windows.UI.Xaml.FocusState.Unfocused ||
                            !String.IsNullOrEmpty(dateTimeInput.Text);
                        floatingLabel.Visibility = showLabel ? Visibility.Visible : Visibility.Collapsed;
                        if (!validationError)
                            fieldBorder.BorderBrush = new SolidColorBrush(
                                dateTimeInput.FocusState != Windows.UI.Xaml.FocusState.Unfocused
                                    ? Color.FromArgb(255, 208, 188, 255)
                                    : Color.FromArgb(255, 147, 143, 153));
                    };
                    dateTimeInput.TextChanged += (s, e) =>
                    {
                        _inputDrafts[draftKey] = dateTimeInput.Text;
                        updateFloatingLabel();
                    };
                    dateTimeInput.GotFocus += (s, e) => updateFloatingLabel();
                    dateTimeInput.LostFocus += (s, e) => updateFloatingLabel();
                    fieldContent.Children.Add(dateTimeInput);
                    fieldContent.Children.Add(floatingLabel);
                    fieldBorder.Child = fieldContent;

                    var choose = new Button {
                        Content = definition == "inputdate" ? "📅" : "🕒",
                        Style = (Style)Application.Current.Resources["AndroidOutlinedButtonStyle"],
                        MinWidth = 48,
                        Margin = new Thickness(0, 0, Scaled(8), 0)
                    };
                    choose.Click += async (s, e) =>
                    {
                        string selectedText = dateTimeInput.Text;
                        if (definition == "inputdate")
                        {
                            DateTime selectedDate;
                            if (!DateTime.TryParseExact(selectedText, "dd.MM.yyyy", CultureInfo.InvariantCulture,
                                DateTimeStyles.None, out selectedDate)) selectedDate = DateTime.Today;
                            DateTime visibleMonth = new DateTime(selectedDate.Year, selectedDate.Month, 1);
                            var calendarGrid = new Grid { Width = 294, Height = 270 };
                            for (int col = 0; col < 7; col++)
                                calendarGrid.ColumnDefinitions.Add(new ColumnDefinition());
                            for (int rowIndex = 0; rowIndex < 7; rowIndex++)
                                calendarGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(rowIndex == 0 ? 30 : 40) });
                            var monthTitle = Text("", 16, Primary, true);
                            var previousMonth = new Button { Content = "‹", MinWidth = 42, MinHeight = 34,
                                Background = Card, Foreground = Primary };
                            var nextMonth = new Button { Content = "›", MinWidth = 42, MinHeight = 34,
                                Background = Card, Foreground = Primary };
                            var monthHeader = new Grid();
                            monthHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                            monthHeader.ColumnDefinitions.Add(new ColumnDefinition());
                            monthHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                            monthHeader.Children.Add(previousMonth);
                            monthTitle.HorizontalAlignment = HorizontalAlignment.Center;
                            monthTitle.VerticalAlignment = VerticalAlignment.Center;
                            Grid.SetColumn(monthTitle, 1); monthHeader.Children.Add(monthTitle);
                            Grid.SetColumn(nextMonth, 2); monthHeader.Children.Add(nextMonth);
                            var calendarContent = new StackPanel();
                            calendarContent.Children.Add(monthHeader);
                            calendarGrid.Margin = new Thickness(0, 6, 0, 0);
                            calendarContent.Children.Add(calendarGrid);
                            var dateDialog = new ContentDialog {
                                Title = widget.Title + " — дата",
                                Content = calendarContent, CloseButtonText = "Отмена",
                                DefaultButton = ContentDialogButton.None
                            };
                            Action paintCalendar = () =>
                            {
                                calendarGrid.Children.Clear();
                                monthTitle.Text = visibleMonth.ToString("MMMM yyyy", CultureInfo.CurrentCulture);
                                string[] weekdays = { "Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс" };
                                for (int col = 0; col < 7; col++)
                                {
                                    var dayName = Text(weekdays[col], 12, Muted, false);
                                    dayName.HorizontalAlignment = HorizontalAlignment.Center;
                                    dayName.VerticalAlignment = VerticalAlignment.Center;
                                    Grid.SetColumn(dayName, col); Grid.SetRow(dayName, 0);
                                    calendarGrid.Children.Add(dayName);
                                }
                                int offset = ((int)visibleMonth.DayOfWeek + 6) % 7;
                                DateTime firstDate = visibleMonth.AddDays(-offset);
                                for (int dayIndex = 0; dayIndex < 42; dayIndex++)
                                {
                                    DateTime day = firstDate.AddDays(dayIndex);
                                    bool inMonth = day.Month == visibleMonth.Month;
                                    var dayButton = new Button {
                                        Content = day.Day.ToString(CultureInfo.InvariantCulture),
                                        MinWidth = 30, MinHeight = 34, Padding = new Thickness(0),
                                        Background = day.Date == selectedDate.Date ? Accent :
                                            new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                                        Foreground = day.Date == selectedDate.Date ?
                                            new SolidColorBrush(Color.FromArgb(255, 56, 30, 114)) :
                                            (inMonth ? Primary : Muted),
                                        BorderThickness = new Thickness(0), FontSize = AndroidDp.ToSp(14, FontScale), Tag = "AndroidSp:14"
                                    };
                                    dayButton.Click += (sender, args) =>
                                    {
                                        selectedDate = day.Date;
                                        dateTimeInput.Text = selectedDate.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);
                                        validationError = false;
                                        fieldBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 147, 143, 153));
                                        _send(entry.Device, widget, dateTimeInput.Text);
                                        dateDialog.Hide();
                                    };
                                    Grid.SetColumn(dayButton, dayIndex % 7);
                                    Grid.SetRow(dayButton, 1 + dayIndex / 7);
                                    calendarGrid.Children.Add(dayButton);
                                }
                            };
                            previousMonth.Click += (sender, args) => { visibleMonth = visibleMonth.AddMonths(-1); paintCalendar(); };
                            nextMonth.Click += (sender, args) => { visibleMonth = visibleMonth.AddMonths(1); paintCalendar(); };
                            paintCalendar();
                            await ShowDialogAsync(dateDialog);
                        }
                        else
                        {
                            DateTime parsedTime;
                            if (!DateTime.TryParseExact(selectedText, "HH:mm", CultureInfo.InvariantCulture,
                                DateTimeStyles.None, out parsedTime)) parsedTime = DateTime.Now;
                            var timeContent = new StackPanel { Orientation = Orientation.Horizontal,
                                HorizontalAlignment = HorizontalAlignment.Center };
                            var hourColumn = new StackPanel { Width = 86 };
                            var minuteColumn = new StackPanel { Width = 86, Margin = new Thickness(12, 0, 0, 0) };
                            var hourInput = new TextBox { Text = parsedTime.ToString("HH", CultureInfo.InvariantCulture),
                                FontSize = AndroidDp.ToSp(24, FontScale), Tag = "AndroidSp:24", TextAlignment = TextAlignment.Center, MinHeight = 48,
                                InputScope = new Windows.UI.Xaml.Input.InputScope { Names = { new Windows.UI.Xaml.Input.InputScopeName(Windows.UI.Xaml.Input.InputScopeNameValue.Number) } } };
                            var minuteInput = new TextBox { Text = parsedTime.ToString("mm", CultureInfo.InvariantCulture),
                                FontSize = AndroidDp.ToSp(24, FontScale), Tag = "AndroidSp:24", TextAlignment = TextAlignment.Center, MinHeight = 48,
                                InputScope = new Windows.UI.Xaml.Input.InputScope { Names = { new Windows.UI.Xaml.Input.InputScopeName(Windows.UI.Xaml.Input.InputScopeNameValue.Number) } } };
                            hourColumn.Children.Add(Text("Часы", 13, Muted, false));
                            hourColumn.Children.Add(hourInput);
                            minuteColumn.Children.Add(Text("Минуты", 13, Muted, false));
                            minuteColumn.Children.Add(minuteInput);
                            timeContent.Children.Add(hourColumn); timeContent.Children.Add(minuteColumn);
                            var timeDialog = new ContentDialog {
                                Title = widget.Title + " — время", Content = timeContent,
                                PrimaryButtonText = "Выбрать", CloseButtonText = "Отмена",
                                DefaultButton = ContentDialogButton.Primary
                            };
                            var result = await ShowDialogAsync(timeDialog);
                            if (result != ContentDialogResult.Primary) return;
                            int hour, minute;
                            if (!Int32.TryParse(hourInput.Text, out hour) || hour < 0 || hour > 23 ||
                                !Int32.TryParse(minuteInput.Text, out minute) || minute < 0 || minute > 59)
                            {
                                validationError = true;
                                fieldBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 255, 82, 82));
                                return;
                            }
                            dateTimeInput.Text = hour.ToString("00", CultureInfo.InvariantCulture) + ":" +
                                minute.ToString("00", CultureInfo.InvariantCulture);
                            validationError = false;
                            fieldBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 147, 143, 153));
                            _send(entry.Device, widget, dateTimeInput.Text);
                        }
                    };
                    var send = ActionButton("Отправить");
                    send.Click += (s, e) =>
                    {
                        DateTime parsed;
                        string format = definition == "inputdate" ? "dd.MM.yyyy" : "HH:mm";
                        if (DateTime.TryParseExact(dateTimeInput.Text.Trim(), format, CultureInfo.InvariantCulture,
                            DateTimeStyles.None, out parsed))
                        {
                            validationError = false;
                            fieldBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 147, 143, 153));
                            _send(entry.Device, widget, parsed.ToString(format, CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            validationError = true;
                            fieldBorder.BorderBrush = new SolidColorBrush(Color.FromArgb(255, 255, 82, 82));
                        }
                    };
                    Grid.SetColumn(fieldBorder, 0);
                    Grid.SetColumn(choose, 1);
                    Grid.SetColumn(send, 2);
                    row.Children.Add(fieldBorder);
                    row.Children.Add(choose);
                    row.Children.Add(send);
                    updateFloatingLabel();
                    body.Children.Add(row);
                }
                else if (definition == "input" || definition == "inputtxt" || definition == "inputdgt")
                {
                    var row = new Grid();
                    row.ColumnDefinitions.Add(new ColumnDefinition());
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var draftKey = entry.Device.Id + "/" + widget.Id;
                    string draft; _inputDrafts.TryGetValue(draftKey, out draft);
                    if (draft != null && draft == (widget.Value ?? "")) { _inputDrafts.Remove(draftKey); draft = null; }
                    var input = new TextBox { Name = "AndroidWidgetInput", PlaceholderText = widget.Title, Text = draft ?? (widget.Value ?? ""),
                        FontSize = AndroidDp.ToSp(16, FontScale), Tag = "AndroidSp:16",
                        Foreground = Primary, Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                        BorderThickness = new Thickness(0), Padding = new Thickness(16, 0, 16, 0),
                        MinWidth = 80, MinHeight = 56, VerticalContentAlignment = VerticalAlignment.Center };
                    input.TextChanged += (s, e) => _inputDrafts[draftKey] = input.Text;
                    if (definition == "inputdgt") input.InputScope = new Windows.UI.Xaml.Input.InputScope { Names = { new Windows.UI.Xaml.Input.InputScopeName(Windows.UI.Xaml.Input.InputScopeNameValue.Number) } };
                    row.Margin = new Thickness(Scaled(16), Scaled(7), Scaled(16), Scaled(7));
                    row.Children.Add(new Border { CornerRadius = new CornerRadius(4), BorderBrush = new SolidColorBrush(Color.FromArgb(255, 147, 143, 153)), BorderThickness = new Thickness(1), Child = input });
                    var send = ActionButton("Отправить");
                    send.Click += (s, e) => { if (String.IsNullOrWhiteSpace(input.Text)) input.PlaceholderText = "Введите значение"; else { _send(entry.Device, widget, input.Text.Trim()); } };
                    Grid.SetColumn(send, 1); row.Children.Add(send); body.Children.Add(row);
                }
                else if (definition == "progressline" || definition == "progress-line")
                {
                    double value; Double.TryParse((widget.Value ?? "").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out value);
                    var max = Math.Max(0.0001, widget.ConfigNumber("max", 100));
                    var progressColumn = new StackPanel { Margin = new Thickness(Scaled(16), Scaled(8), Scaled(16), Scaled(8)) };
                    var progressHeader = new Grid();
                    progressHeader.ColumnDefinitions.Add(new ColumnDefinition());
                    progressHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    progressHeader.Children.Add(Text(widget.Title, 17, Primary, false));
                    var progressValue = Text(Format(value) + " / " + Format(max), 16, Primary, false);
                    Grid.SetColumn(progressValue, 1);
                    progressHeader.Children.Add(progressValue);
                    progressColumn.Children.Add(progressHeader);
                    double fraction = Math.Max(0, Math.Min(1, value / max));
                    double strokeDp = Math.Max(2, widget.ConfigNumber("stroke", 10));
                    double stroke = strokeDp * (LayoutScale > 0 ? LayoutScale : 1.0);
                    var progressCanvas = new Canvas { Height = (strokeDp + 8) * LayoutScale, MinHeight = (strokeDp + 8) * LayoutScale,
                        Tag = "AndroidDpScaled", HorizontalAlignment = HorizontalAlignment.Stretch, Margin = new Thickness(0, 5 * LayoutScale, 0, 0) };
                    Action paintProgress = () =>
                    {
                        progressCanvas.Children.Clear();
                        double width = Math.Max(1, progressCanvas.ActualWidth);
                        double y = Math.Max(1, progressCanvas.ActualHeight) / 2.0;
                        var track = new Border { Width = Math.Max(0, width - stroke), Height = stroke,
                            Background = new SolidColorBrush(Color.FromArgb(255, 85, 85, 85)),
                            CornerRadius = new CornerRadius(stroke / 2.0) };
                        Canvas.SetLeft(track, stroke / 2.0); Canvas.SetTop(track, y - stroke / 2.0);
                        progressCanvas.Children.Add(track);
                        var active = new Border { Width = Math.Max(0, (width - stroke) * fraction), Height = stroke,
                            Background = new SolidColorBrush(Color.FromArgb(255, 208, 188, 255)), CornerRadius = new CornerRadius(stroke / 2.0) };
                        Canvas.SetLeft(active, stroke / 2.0); Canvas.SetTop(active, y - stroke / 2.0);
                        progressCanvas.Children.Add(active);
                    };
                    progressCanvas.SizeChanged += (s, e) => paintProgress();
                    progressColumn.Children.Add(progressCanvas);
                    body.Children.Add(progressColumn);
                }
                else if (definition == "progressround" || definition == "progress-round" || definition == "fillgauge")
                {
                    double value;
                    Double.TryParse((widget.Value ?? "").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out value);
                    var max = definition == "fillgauge" ? 100 : Math.Max(0.0001, widget.ConfigNumber("max", 100));
                    var gauge = new Grid { Margin = new Thickness(Scaled(16), Scaled(8), Scaled(16), Scaled(8)) };
                    gauge.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(definition == "fillgauge" ? 86 : 82) });
                    gauge.ColumnDefinitions.Add(new ColumnDefinition());
                    gauge.Children.Add(RenderCircularGauge(value, max, definition == "fillgauge", widget.ReadConfig(), LayoutScale));
                    var details = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(Scaled(12), 0, 0, 0) };
                    details.Children.Add(Text(widget.Title, 17, Primary, false));
                    details.Children.Add(Text(definition == "fillgauge"
                        ? "0 … 100 %"
                        : Format(value) + " / " + Format(max),
                        definition == "fillgauge" ? 12 : 16, Primary, false));
                    Grid.SetColumn(details, 1);
                    gauge.Children.Add(details);
                    body.Children.Add(gauge);
                }
                else if (IsChartWidget(widget, definition))
                {
                    var chart = RenderChart(widget, entry.Device);
                    chart.Margin = new Thickness(Scaled(16), Scaled(8), Scaled(16), Scaled(8));
                    body.Children.Add(chart);
                }
                else if (definition.StartsWith("anydata") ||
                    String.Equals(widget.Type, "VALUE", StringComparison.OrdinalIgnoreCase) ||
                    String.Equals(widget.Type, "STATUS", StringComparison.OrdinalIgnoreCase))
                {
                    // Mirror Android's anydata/status row: icon, title and a colored
                    // value pill. Threshold colors come from this widget's own config.
                    var config = widget.ReadConfig();
                    double numericValue;
                    bool hasNumber = Double.TryParse((widget.Value ?? "").Trim().Replace(',', '.'),
                        NumberStyles.Any, CultureInfo.InvariantCulture, out numericValue);
                    var suffix = String.IsNullOrWhiteSpace(widget.Unit)
                        ? Convert.ToString(config.ContainsKey("after") ? config["after"] : "").Trim()
                        : widget.Unit;
                    string iconName = Convert.ToString(config.ContainsKey("icon") ? config["icon"] : "").Trim().ToLowerInvariant();
                    string iconGlyph = iconName == "thermometer" ? "🌡" :
                        iconName == "water" ? "💧" : iconName == "walk" ? "🚶" :
                        iconName == "body" ? "◉" : iconName == "speedometer" ? "◌" :
                        iconName == "sunny" ? "☀" : "•";
                    var valueBrush = WidgetValueBrush(config, hasNumber ? numericValue : Double.NaN, widget.StatusColor);
                    var sensorRow = new Grid {
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(Scaled(16), Scaled(7), Scaled(16), Scaled(7))
                    };
                    sensorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                    sensorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    sensorRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    var icon = IconText(iconGlyph, 21, Primary, false);
                    icon.VerticalAlignment = VerticalAlignment.Center;
                    sensorRow.Children.Add(icon);
                    var sensorName = Text(widget.Title, 17, Primary, false);
                    sensorName.VerticalAlignment = VerticalAlignment.Center;
                    sensorName.Margin = new Thickness(0, 0, Scaled(6), 0);
                    Grid.SetColumn(sensorName, 1);
                    sensorRow.Children.Add(sensorName);
                    var valueText = String.IsNullOrWhiteSpace(widget.Value) ? "—" : widget.Value;
                    if (!String.IsNullOrWhiteSpace(suffix)) valueText += " " + suffix;
                    var sensorValue = new TextBlock {
                        Text = valueText,
                        FontSize = AndroidDp.ToSp(20, FontScale), Tag = "AndroidSp:20",
                        Foreground = valueBrush,
                        FontWeight = Windows.UI.Text.FontWeights.SemiBold,
                        TextAlignment = TextAlignment.Right,
                        TextWrapping = TextWrapping.Wrap,
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    var sensorValuePill = new Border {
                        CornerRadius = new CornerRadius(14),
                        Padding = new Thickness(Scaled(12), Scaled(8), Scaled(12), Scaled(8)),
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Background = new SolidColorBrush(Color.FromArgb(46,
                            ((SolidColorBrush)valueBrush).Color.R,
                            ((SolidColorBrush)valueBrush).Color.G,
                            ((SolidColorBrush)valueBrush).Color.B)),
                        Child = sensorValue
                    };
                    Grid.SetColumn(sensorValuePill, 2);
                    sensorRow.Children.Add(sensorValuePill);
                    body.Children.Add(sensorRow);
                }
                else
                {
                    var genericRow = new Grid {
                        Margin = new Thickness(Scaled(16), Scaled(7), Scaled(16), Scaled(7)),
                        VerticalAlignment = VerticalAlignment.Center
                    };
                    genericRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
                    genericRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    genericRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                    genericRow.Children.Add(IconText("•", 21, Primary, false));
                    var genericTitle = Text(widget.Title, 17, Primary, false);
                    Grid.SetColumn(genericTitle, 1);
                    genericRow.Children.Add(genericTitle);
                    var genericValue = Text((String.IsNullOrWhiteSpace(widget.Value) ? "—" : widget.Value) +
                        (String.IsNullOrWhiteSpace(widget.Unit) ? "" : " " + widget.Unit), 18, Primary, false);
                    genericValue.TextWrapping = TextWrapping.Wrap;
                    genericValue.TextAlignment = TextAlignment.Right;
                    genericValue.HorizontalAlignment = HorizontalAlignment.Right;
                    Grid.SetColumn(genericValue, 2);
                    genericRow.Children.Add(genericValue);
                    body.Children.Add(genericRow);
                }

                if (!String.IsNullOrWhiteSpace(widget.StatusInfo))
                {
                    var statusInfo = Text(widget.StatusInfo, 12,
                        String.IsNullOrWhiteSpace(widget.StatusColor) ? Muted : WidgetStatusBrush(widget.StatusColor, Muted), true);
                    statusInfo.Margin = new Thickness(Scaled(50), 0, Scaled(16), Scaled(4));
                    body.Children.Add(statusInfo);
                }
                if (_showLastUpdated && widget.LastUpdatedUnixMs > 0)
                {
                    long age = Math.Max(0, (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - widget.LastUpdatedUnixMs) / 1000);
                    string ageText = age < 60 ? Math.Max(1, age) + " сек назад" : age < 3600 ? (age / 60) + " мин назад" : age < 86400 ? (age / 3600) + " ч назад" : (age / 86400) + " дн назад";
                    var ageLabel = Text("обновлено " + ageText, 10, Muted, false);
                    ageLabel.Tag = "DashboardAge";
                    ageLabel.Margin = new Thickness(Scaled(50), 0, Scaled(16), Scaled(2));
                    body.Children.Add(ageLabel);
                    _dashboardAgeLabels.Add(Tuple.Create(ageLabel, widget.LastUpdatedUnixMs));
                }
                if (!entry.Device.Online)
                {
                    var offline = Text("Офлайн", 12, new SolidColorBrush(Color.FromArgb(255, 255, 138, 128)), true);
                    offline.Margin = new Thickness(Scaled(50), 0, Scaled(16), Scaled(3));
                    body.Children.Add(offline);
                }
                if (!String.IsNullOrWhiteSpace(widget.CommandState))
                {
                    string state = widget.CommandState.ToUpperInvariant();
                    string message = state == "PENDING" ? "Ожидаю подтверждение ESP32: " + widget.ExpectedCommandValue :
                        state == "CONFIRMED" ? "ESP32 подтвердил выполнение" :
                        state == "TIMED_OUT" ? "Ответ ESP32 не получен" :
                        state == "SEND_FAILED" ? "Команда не отправлена" : "";
                    if (message.Length > 0)
                    {
                        var stateColor = state == "CONFIRMED"
                            ? new SolidColorBrush(Color.FromArgb(255, 129, 199, 132))
                            : state == "PENDING"
                                ? new SolidColorBrush(Color.FromArgb(255, 255, 204, 128))
                                : new SolidColorBrush(Color.FromArgb(255, 255, 138, 128));
                        var stateLabel = Text(message, 12, stateColor, true);
                        stateLabel.Margin = new Thickness(Scaled(16), Scaled(2), Scaled(16), Scaled(5));
                        body.Children.Add(stateLabel);
                    }
                }
                Border previousRow;
                if (_renderedWidgetRows.TryGetValue(rowKey, out previousRow))
                {
                    int previousIndex = _host.Children.IndexOf(previousRow);
                    if (previousIndex >= 0) _host.Children[previousIndex] = card;
                    else _host.Children.Add(card);
                }
                else
                {
                    _host.Children.Add(card);
                }
                _renderedWidgetRows[rowKey] = card;
                _renderedWidgetSignatures[rowKey] = rowSignature;
            }
        }


        private Grid WidgetControlRow(string title)
        {
            var grid = new Grid {
                Margin = new Thickness(Scaled(16), Scaled(6), Scaled(16), Scaled(6)),
                VerticalAlignment = VerticalAlignment.Center
            };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(34) });
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var icon = IconText("◉", 22, new SolidColorBrush(Color.FromArgb(255, 128, 101, 232)), false);
            icon.VerticalAlignment = VerticalAlignment.Center;
            grid.Children.Add(icon);
            var label = Text(title, 18, Primary, false);
            label.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(label, 1);
            grid.Children.Add(label);
            return grid;
        }

        private static bool IsChartWidget(WidgetModel widget, string definition)
        {
            if ((definition ?? "").StartsWith("chart", StringComparison.OrdinalIgnoreCase))
                return true;

            var config = widget.ReadConfig();
            object configuredWidget;
            return config.TryGetValue("widget", out configuredWidget) &&
                String.Equals(Convert.ToString(configuredWidget, CultureInfo.InvariantCulture),
                    "chart", StringComparison.OrdinalIgnoreCase);
        }

        private FrameworkElement RenderChart(WidgetModel widget, DeviceModel device)
        {
            var panel = new StackPanel();
            var config = widget.ReadConfig();
            var definition = widget.EffectiveDefinition ?? "";
            int visiblePointCount = 0;
            int selectedPointIndex = -1;
            try
            {
                var root = JObject.Parse(widget.Value ?? "{}");
                var status = root["status"] as JArray;
                int maxCount = Math.Max(20, Math.Min(600, (int)widget.ConfigNumber("maxCount", 240)));
                var series = new List<List<double>>();
                var pointTimes = new List<long>();
                if (status != null)
                {
                    // Parse only the visible tail. The previous implementation parsed
                    // the complete retained MQTT JSON array and discarded all but the
                    // last maxCount points afterwards, wasting CPU and allocations.
                    foreach (var point in status.OfType<JObject>().Skip(Math.Max(0, status.Count - maxCount)))
                    {
                        var pointValues = new double?[3];
                        int requiredSeries = 0;
                        for (int n = 1; n <= 3; n++)
                        {
                            var token = point["y" + n];
                            double number;
                            if (token != null &&
                                Double.TryParse(Convert.ToString(token, CultureInfo.InvariantCulture),
                                    NumberStyles.Any, CultureInfo.InvariantCulture, out number) &&
                                !Double.IsNaN(number) && !Double.IsInfinity(number))
                            {
                                pointValues[n - 1] = number;
                                requiredSeries = n;
                            }
                        }
                        if (requiredSeries == 0) continue;

                        // Keep one x-position per source point. Missing y2/y3 values
                        // remain gaps instead of shifting the later samples left.
                        while (series.Count < requiredSeries)
                            series.Add(Enumerable.Repeat(Double.NaN, pointTimes.Count).ToList());
                        for (int n = 0; n < series.Count; n++)
                            series[n].Add(pointValues[n] ?? Double.NaN);
                        pointTimes.Add((long?)point["x"] ?? long.MinValue);
                    }
                }
                series = series.Select(values => values.Skip(Math.Max(0, values.Count - maxCount)).ToList()).ToList();
                pointTimes = pointTimes.Skip(Math.Max(0, pointTimes.Count - maxCount)).ToList();
                string historyKey = (device.Id ?? "") + "/" + (widget.Id ?? "");
                if (series.Count == 0)
                {
                    _historyPendingPanels[historyKey] = panel;
                    IList<HistoryPoint> cachedHistory;
                    DateTimeOffset cachedAt;
                    bool hasFreshCache = _historyCache.TryGetValue(historyKey, out cachedHistory) &&
                        cachedHistory != null &&
                        _historyCacheTimes.TryGetValue(historyKey, out cachedAt) &&
                        DateTimeOffset.UtcNow - cachedAt < TimeSpan.FromSeconds(30);
                    if (hasFreshCache)
                    {
                        RenderHistoryChart(panel, widget, definition, config, cachedHistory, maxCount);
                    }
                    else
                    {
                        panel.Children.Add(Text(widget.Title, 17, Primary, false));
                        var loading = Text(_loadHistory == null ? "Нет точек графика" : "Загружаю историю измерений…", 13, Muted, false);
                        panel.Children.Add(loading);
                        if (_loadHistory != null && _historyLoads.Add(historyKey))
                            LoadChartHistoryAsync(historyKey, device.Id, widget, definition, config, maxCount);
                    }
                    return panel;
                }
                _historyPendingPanels.Remove(historyKey);
                visiblePointCount = series.Max(values => values.Count);
                var isBar = String.Equals(Convert.ToString(config.ContainsKey("type") ? config["type"] : ""), "bar", StringComparison.OrdinalIgnoreCase)
                    || definition == "chart3" || definition == "chart4";
                var titleRow = new Grid { VerticalAlignment = VerticalAlignment.Center };
                titleRow.ColumnDefinitions.Add(new ColumnDefinition());
                titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                titleRow.Children.Add(Text(widget.Title, 17, Primary, false));
                var pointCountLabel = Text("Точек: " + visiblePointCount, 12, Muted, false);
                Grid.SetColumn(pointCountLabel, 1);
                titleRow.Children.Add(pointCountLabel);
                panel.Children.Add(titleRow);

                object namesRaw;
                if (config.TryGetValue("series", out namesRaw))
                {
                    var names = namesRaw as JArray;
                    if (names != null && names.Count > 0)
                        panel.Children.Add(Text(String.Join(" • ", names.Select(x => Convert.ToString(x))), 12, Muted, false));
                }
                var selectedPointInfo = Text("Выбери точку на графике", 13, new SolidColorBrush(Color.FromArgb(255, 144, 202, 249)), false);
                selectedPointInfo.Margin = new Thickness(0, Scaled(5), 0, Scaled(3));
                panel.Children.Add(selectedPointInfo);
                panel.Children.Add(new Border { Height = 4 * LayoutScale, Tag = "AndroidDpScaled" });

                var canvas = new Canvas { Height = 180 * LayoutScale, MinHeight = 180 * LayoutScale, MinWidth = 0,
                    Background = new SolidColorBrush(Color.FromArgb(255, 32, 32, 32)),
                    Tag = "AndroidDpScaled", HorizontalAlignment = HorizontalAlignment.Stretch };
                selectedPointIndex = Math.Max(0, visiblePointCount / 2);
                int chartPointCount = Math.Max(1, visiblePointCount);
                double chartZoom = 1.0;
                double chartPanOffset = 0.0;
                double chartFocusFraction = 0.5;
                double chartFirstIndex = 0.0;
                double chartLastIndex = Math.Max(0, chartPointCount - 1);
                double chartLayoutScale = LayoutScale > 0 ? LayoutScale : 1.0;
                Action updateChartRange = () =>
                {
                    double visibleCount = Math.Max(1.0, chartPointCount / chartZoom);
                    chartLastIndex = Math.Max(0, (chartPointCount - 1.0) - chartPanOffset);
                    chartFirstIndex = Math.Max(0, chartLastIndex - visibleCount + 1.0);
                    if (chartFirstIndex > chartLastIndex) chartFirstIndex = chartLastIndex;
                };
                Action redrawChart = () =>
                {
                    updateChartRange();
                    DrawChart(canvas, series, isBar, (int)widget.ConfigNumber("pointRadius", 2) > 0,
                        LayoutScale, FontScale, selectedPointIndex, pointTimes, chartFirstIndex, chartLastIndex);
                };
                Func<double, double> chartTimeAt = index =>
                {
                    int low = Math.Max(0, Math.Min(pointTimes.Count - 1, (int)Math.Floor(index)));
                    int high = Math.Max(low, Math.Min(pointTimes.Count - 1, (int)Math.Ceiling(index)));
                    return pointTimes[low] + (pointTimes[high] - (double)pointTimes[low]) * (index - Math.Floor(index));
                };
                canvas.ManipulationMode = ManipulationModes.TranslateX | ManipulationModes.Scale;
                var chartActivePointers = new HashSet<uint>();
                bool chartManipulated = false;
                canvas.ManipulationStarted += (sender, args) =>
                {
                    double left = 42 * chartLayoutScale;
                    double plotWidth = Math.Max(1, canvas.ActualWidth - left - 10 * chartLayoutScale);
                    chartFocusFraction = Math.Max(0, Math.Min(1, (args.Position.X - left) / plotWidth));
                };
                canvas.ManipulationDelta += (sender, args) =>
                {
                    if (Math.Abs(args.Delta.Scale - 1.0) > 0.0001 ||
                        Math.Abs(args.Delta.Translation.X) > 1.0)
                        chartManipulated = true;
                    if (chartPointCount < 3) return;
                    double oldFirst = chartFirstIndex;
                    double oldLast = chartLastIndex;
                    if (args.Delta.Scale > 0 && Math.Abs(args.Delta.Scale - 1.0) > 0.0001)
                    {
                        double focus = oldFirst + (oldLast - oldFirst) * chartFocusFraction;
                        chartZoom = Math.Max(1.0, Math.Min(20.0, chartZoom * args.Delta.Scale));
                        double newCount = Math.Max(1.0, chartPointCount / chartZoom);
                        double desiredEnd = focus + newCount * (1.0 - chartFocusFraction);
                        chartPanOffset = Math.Max(0, Math.Min(chartPointCount - newCount, (chartPointCount - 1.0) - desiredEnd));
                    }
                    if (Math.Abs(args.Delta.Translation.X) > 0.01)
                    {
                        double visibleCount = Math.Max(1.0, chartPointCount / chartZoom);
                        double plotWidth = Math.Max(1, canvas.ActualWidth - 52 * chartLayoutScale);
                        chartPanOffset = Math.Max(0, Math.Min(chartPointCount - visibleCount,
                            chartPanOffset + (args.Delta.Translation.X / plotWidth) * visibleCount));
                    }
                    redrawChart();
                };
                canvas.SizeChanged += (s, e) => redrawChart();
                updateChartRange();
                redrawChart();
                string initialTimeText = "Время неизвестно";
                if (selectedPointIndex < pointTimes.Count && pointTimes[selectedPointIndex] > 0 &&
                    pointTimes[selectedPointIndex] != Int64.MinValue)
                {
                    try
                    {
                        long stamp = pointTimes[selectedPointIndex];
                        var time = stamp > 100000000000L
                            ? DateTimeOffset.FromUnixTimeMilliseconds(stamp)
                            : DateTimeOffset.FromUnixTimeSeconds(stamp);
                        initialTimeText = time.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.CurrentCulture);
                    }
                    catch { }
                }
                var initialValuesText = new List<string>();
                for (int seriesIndex = 0; seriesIndex < series.Count; seriesIndex++)
                {
                    var values = series[seriesIndex];
                    if (values.Count == 0) continue;
                    int valueIndex = visiblePointCount <= 1 ? 0 :
                        (int)Math.Round(selectedPointIndex * (values.Count - 1.0) / (visiblePointCount - 1.0));
                    initialValuesText.Add("y" + (seriesIndex + 1) + ": " + Format(values[Math.Max(0, Math.Min(values.Count - 1, valueIndex))]));
                }
                selectedPointInfo.Text = initialTimeText + "   •   " + String.Join("   ", initialValuesText);
                selectedPointInfo.Margin = new Thickness(0, Scaled(5), 0, Scaled(3));
                canvas.IsHitTestVisible = true;
                Windows.Foundation.Point chartPointerDown = new Windows.Foundation.Point();
                canvas.PointerPressed += (sender, args) =>
                {
                    chartActivePointers.Add(args.Pointer.PointerId);
                    chartPointerDown = args.GetCurrentPoint(canvas).Position;
                    canvas.CapturePointer(args.Pointer);
                };
                canvas.PointerReleased += (sender, args) =>
                {
                    chartActivePointers.Remove(args.Pointer.PointerId);
                    if (chartManipulated)
                    {
                        if (chartActivePointers.Count == 0) chartManipulated = false;
                        return;
                    }
                    if (chartActivePointers.Count > 0) return;
                    var position = args.GetCurrentPoint(canvas).Position;
                    double dx = position.X - chartPointerDown.X;
                    double dy = position.Y - chartPointerDown.Y;
                    if ((dx * dx) + (dy * dy) > 64.0) return;
                    int pointCount = series.Count == 0 ? 0 : series.Max(values => values.Count);
                    if (pointCount <= 0) return;
                    double scale = LayoutScale > 0 ? LayoutScale : 1.0;
                    double left = 42 * scale;
                    double right = canvas.ActualWidth - 10 * scale;
                    if (position.X < left || position.X > right) return;
                    double plotWidth = Math.Max(1, right - left);
                    double relative = Math.Max(0, Math.Min(1, (position.X - left) / plotWidth));
                    double targetIndex = chartFirstIndex + relative * Math.Max(0, chartLastIndex - chartFirstIndex);
                    if (pointTimes.Count == pointCount &&
                        pointTimes.All(stamp => stamp > 0 && stamp != Int64.MinValue) &&
                        pointTimes.Zip(pointTimes.Skip(1), (first, second) => second >= first).All(valid => valid))
                    {
                        double firstStamp = chartTimeAt(chartFirstIndex);
                        double lastStamp = chartTimeAt(chartLastIndex);
                        double targetStamp = firstStamp + (lastStamp - firstStamp) * relative;
                        selectedPointIndex = Enumerable.Range(0, pointCount)
                            .OrderBy(index => Math.Abs(pointTimes[index] - targetStamp)).First();
                    }
                    else
                    {
                        selectedPointIndex = Math.Max(0, Math.Min(pointCount - 1, (int)Math.Round(targetIndex)));
                    }
                    string timeText = "Время неизвестно";
                    if (selectedPointIndex < pointTimes.Count && pointTimes[selectedPointIndex] > 0 &&
                        pointTimes[selectedPointIndex] != Int64.MinValue)
                    {
                        try
                        {
                            long stamp = pointTimes[selectedPointIndex];
                            var time = stamp > 100000000000L
                                ? DateTimeOffset.FromUnixTimeMilliseconds(stamp)
                                : DateTimeOffset.FromUnixTimeSeconds(stamp);
                            timeText = time.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.CurrentCulture);
                        }
                        catch { }
                    }
                    var valuesText = new List<string>();
                    for (int seriesIndex = 0; seriesIndex < series.Count; seriesIndex++)
                    {
                        var values = series[seriesIndex];
                        if (values.Count == 0) continue;
                        if (selectedPointIndex >= values.Count ||
                            Double.IsNaN(values[selectedPointIndex]) || Double.IsInfinity(values[selectedPointIndex])) continue;
                        valuesText.Add("y" + (seriesIndex + 1) + ": " + Format(values[selectedPointIndex]));
                    }
                    selectedPointInfo.Text = timeText + "   •   " + String.Join("   ", valuesText);
                    redrawChart();
                };
                panel.Children.Add(canvas);
                string chartDescription = definition == "chart1" ? "График без точек" :
                    definition == "chart2" ? "График с точками" :
                    definition == "chart3" ? "Дневной" :
                    definition == "chart4" ? "Часовой" :
                    definition == "chart5" ? "Двойной" :
                    definition == "chart6" ? "Тройной" : "График";
                panel.Children.Add(Text(chartDescription, 12, Muted, false));
            }
            catch { panel.Children.Add(Text("Данные графика пока недоступны", 13, Muted, true)); }
            return panel;
        }

        private async void LoadChartHistoryAsync(string historyKey, string deviceId, WidgetModel widget,
            string definition, IDictionary<string, object> config, int maxCount)
        {
            IList<HistoryPoint> points = null;
            try
            {
                // A zero lower bound requests all retained points, matching Android's
                // loadSince(..., since = null) fallback when MQTT has no chart payload.
                points = await _loadHistory(deviceId, widget.Id, 0L);
            }
            catch { }
            finally { _historyLoads.Remove(historyKey); }

            if (points != null)
            {
                _historyCache[historyKey] = points;
                _historyCacheTimes[historyKey] = DateTimeOffset.UtcNow;
            }
            StackPanel targetPanel;
            if (!_historyPendingPanels.TryGetValue(historyKey, out targetPanel)) return;

            targetPanel.Children.Clear();
            if (points == null || points.Count == 0)
            {
                targetPanel.Children.Add(Text(widget.Title, 17, Primary, true));
                targetPanel.Children.Add(Text("Нет точек графика", 13, Muted, true));
                if (_applyLayout != null) _applyLayout();
                return;
            }
            RenderHistoryChart(targetPanel, widget, definition, config, points, maxCount);
            if (_applyLayout != null) _applyLayout();
        }

        private void RenderHistoryChart(StackPanel panel, WidgetModel widget, string definition,
            IDictionary<string, object> config, IList<HistoryPoint> points, int maxCount)
        {
            var visible = points.Skip(Math.Max(0, points.Count - maxCount))
                .Where(point => point != null && !Double.IsNaN(point.Value) && !Double.IsInfinity(point.Value))
                .OrderBy(point => point.Timestamp).ToList();
            if (visible.Count == 0)
            {
                panel.Children.Add(Text(widget.Title, 17, Primary, false));
                panel.Children.Add(Text("Нет точек графика", 13, Muted, true));
                return;
            }

            var titleRow = new Grid { VerticalAlignment = VerticalAlignment.Center };
            titleRow.ColumnDefinitions.Add(new ColumnDefinition());
            titleRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            titleRow.Children.Add(Text(widget.Title, 17, Primary, false));
            var countLabel = Text("Точек: " + visible.Count, 12, Muted, false);
            Grid.SetColumn(countLabel, 1);
            titleRow.Children.Add(countLabel);
            panel.Children.Add(titleRow);

            var seriesNames = config.ContainsKey("series") ? config["series"] as JArray : null;
            if (seriesNames != null && seriesNames.Count > 0)
                panel.Children.Add(Text(String.Join(" • ", seriesNames.Select(x => Convert.ToString(x))), 12, Muted, false));

            var series = new List<List<double>> { visible.Select(point => point.Value).ToList() };
            var pointTimes = visible.Select(point => point.Timestamp).ToList();
            bool isBar = String.Equals(Convert.ToString(config.ContainsKey("type") ? config["type"] : ""),
                "bar", StringComparison.OrdinalIgnoreCase) || definition == "chart3" || definition == "chart4";

            int selectedPointIndex = visible.Count - 1;
            var selectedInfo = Text("", 13, new SolidColorBrush(Color.FromArgb(255, 144, 202, 249)), false);
            selectedInfo.Margin = new Thickness(0, Scaled(5), 0, Scaled(3));
            panel.Children.Add(selectedInfo);

            var canvas = new Canvas {
                Height = 180 * LayoutScale, MinHeight = 180 * LayoutScale, MinWidth = 0,
                Background = new SolidColorBrush(Color.FromArgb(255, 32, 32, 32)),
                Tag = "AndroidDpScaled", HorizontalAlignment = HorizontalAlignment.Stretch
            };
            double zoom = 1.0;
            long panOffsetMs = 0L;
            double focusFraction = 0.5;
            double firstIndex = 0.0;
            double lastIndex = Math.Max(0, visible.Count - 1);
            double layoutScale = LayoutScale > 0 ? LayoutScale : 1.0;
            long fullStart = pointTimes.First();
            long fullEnd = pointTimes.Last();
            long totalDuration = Math.Max(1L, fullEnd - fullStart);

            Func<double, long> timestampAtIndex = index =>
            {
                int low = Math.Max(0, Math.Min(pointTimes.Count - 1, (int)Math.Floor(index)));
                int high = Math.Max(low, Math.Min(pointTimes.Count - 1, (int)Math.Ceiling(index)));
                double fraction = index - Math.Floor(index);
                return pointTimes[low] + (long)((pointTimes[high] - (double)pointTimes[low]) * fraction);
            };
            Func<long, double> indexAtTimestamp = timestamp =>
            {
                int low = 0, high = pointTimes.Count - 1;
                while (low < high)
                {
                    int mid = (low + high) / 2;
                    if (pointTimes[mid] < timestamp) low = mid + 1;
                    else high = mid;
                }
                if (low <= 0) return 0;
                long before = pointTimes[low - 1], after = pointTimes[low];
                double fraction = after <= before ? 0 :
                    Math.Max(0, Math.Min(1, (timestamp - before) / (double)(after - before)));
                return (low - 1) + fraction;
            };
            Func<long> visibleDuration = () => Math.Max(1L, (long)(totalDuration / zoom));
            Action updateRange = () =>
            {
                long endTime = fullEnd - panOffsetMs;
                long startTime = endTime - visibleDuration();
                firstIndex = Math.Max(0, Math.Min(visible.Count - 1, indexAtTimestamp(startTime)));
                lastIndex = Math.Max(firstIndex, Math.Min(visible.Count - 1, indexAtTimestamp(endTime)));
            };
            Action redraw = () =>
            {
                updateRange();
                DrawChart(canvas, series, isBar, (int)widget.ConfigNumber("pointRadius", 2) > 0,
                    LayoutScale, FontScale, selectedPointIndex, pointTimes, firstIndex, lastIndex);
            };
            Action updateSelection = () =>
            {
                selectedPointIndex = Math.Max(0, Math.Min(visible.Count - 1, selectedPointIndex));
                DateTimeOffset timestamp;
                try { timestamp = DateTimeOffset.FromUnixTimeMilliseconds(pointTimes[selectedPointIndex]).ToLocalTime(); }
                catch { timestamp = DateTimeOffset.MinValue; }
                string timeText = timestamp == DateTimeOffset.MinValue
                    ? "Время неизвестно"
                    : timestamp.ToString("dd.MM.yyyy HH:mm:ss", CultureInfo.CurrentCulture);
                selectedInfo.Text = timeText + "   •   " + Format(visible[selectedPointIndex].Value) +
                    (String.IsNullOrEmpty(widget.Unit) ? "" : " " + widget.Unit);
            };

            canvas.ManipulationMode = ManipulationModes.TranslateX | ManipulationModes.Scale;
            bool manipulated = false;
            var activePointers = new HashSet<uint>();
            canvas.ManipulationStarted += (sender, args) =>
            {
                double left = 42 * layoutScale;
                double plotWidth = Math.Max(1, canvas.ActualWidth - left - 10 * layoutScale);
                focusFraction = Math.Max(0, Math.Min(1, (args.Position.X - left) / plotWidth));
            };
            canvas.ManipulationDelta += (sender, args) =>
            {
                if (Math.Abs(args.Delta.Scale - 1.0) > 0.0001 ||
                    Math.Abs(args.Delta.Translation.X) > 1.0)
                    manipulated = true;
                if (visible.Count < 3) return;
                long oldDuration = visibleDuration();
                long oldEnd = fullEnd - panOffsetMs;
                long oldStart = oldEnd - oldDuration;
                long focusTime = oldStart + (long)((oldEnd - oldStart) * focusFraction);
                if (args.Delta.Scale > 0 && Math.Abs(args.Delta.Scale - 1.0) > 0.0001)
                {
                    zoom = Math.Max(1.0, Math.Min(20.0, zoom * args.Delta.Scale));
                    long newDuration = visibleDuration();
                    long desiredEnd = focusTime + (long)(newDuration * (1.0 - focusFraction));
                    panOffsetMs = Math.Max(0L, Math.Min(totalDuration - newDuration, fullEnd - desiredEnd));
                }
                if (Math.Abs(args.Delta.Translation.X) > 0.01)
                {
                    long duration = visibleDuration();
                    double plotWidth = Math.Max(1, canvas.ActualWidth - 52 * layoutScale);
                    long shift = (long)(args.Delta.Translation.X / plotWidth * duration);
                    panOffsetMs = Math.Max(0L, Math.Min(totalDuration - duration, panOffsetMs + shift));
                }
                redraw();
            };
            canvas.SizeChanged += (sender, args) => redraw();

            Windows.Foundation.Point pointerDown = new Windows.Foundation.Point();
            canvas.PointerPressed += (sender, args) =>
            {
                activePointers.Add(args.Pointer.PointerId);
                pointerDown = args.GetCurrentPoint(canvas).Position;
                canvas.CapturePointer(args.Pointer);
            };
            canvas.PointerReleased += (sender, args) =>
            {
                activePointers.Remove(args.Pointer.PointerId);
                if (manipulated)
                {
                    if (activePointers.Count == 0) manipulated = false;
                    return;
                }
                if (activePointers.Count > 0) return;
                var position = args.GetCurrentPoint(canvas).Position;
                double dx = position.X - pointerDown.X;
                double dy = position.Y - pointerDown.Y;
                if (dx * dx + dy * dy > 64.0) return;
                double left = 42 * layoutScale;
                double right = canvas.ActualWidth - 10 * layoutScale;
                if (position.X < left || position.X > right) return;
                double fraction = Math.Max(0, Math.Min(1, (position.X - left) / Math.Max(1, right - left)));
                long startTime = fullEnd - panOffsetMs - visibleDuration();
                long targetTime = startTime + (long)(visibleDuration() * fraction);
                selectedPointIndex = Enumerable.Range(0, visible.Count)
                    .OrderBy(index => Math.Abs(pointTimes[index] - targetTime)).First();
                updateSelection();
                redraw();
            };
            canvas.PointerCanceled += (sender, args) =>
            {
                activePointers.Remove(args.Pointer.PointerId);
                if (activePointers.Count == 0) manipulated = false;
                canvas.ReleasePointerCapture(args.Pointer);
            };

            updateRange();
            updateSelection();
            redraw();
            panel.Children.Add(new Border { Height = 4 * LayoutScale, Tag = "AndroidDpScaled" });
            panel.Children.Add(canvas);

            string chartDescription = definition == "chart1" ? "График без точек" :
                definition == "chart2" ? "График с точками" :
                definition == "chart3" ? "Дневной" :
                definition == "chart4" ? "Часовой" :
                definition == "chart5" ? "Двойной" :
                definition == "chart6" ? "Тройной" : "График";
            panel.Children.Add(Text(chartDescription + " • локальная история", 12, Muted, false));
        }

        private static void DrawChart(Canvas canvas, List<List<double>> series, bool bars, bool showPoints, double layoutScale, double fontScale, int selectedIndex,
            IList<long> pointTimes = null, double firstIndex = 0, double lastIndex = -1)
        {
            canvas.Children.Clear();
            double scale = layoutScale > 0 ? layoutScale : 1.0;
            double width = Math.Max(1, canvas.ActualWidth);
            double height = Math.Max(1, canvas.ActualHeight);
            double left = 42 * scale, rightPadding = 10 * scale, top = 30 * scale, bottom = 27 * scale;
            int pointCount = series.Count == 0 ? 0 : series.Max(values => values.Count);
            if (pointCount <= 0) return;
            if (lastIndex < 0) lastIndex = pointCount - 1;
            firstIndex = Math.Max(0, Math.Min(pointCount - 1, firstIndex));
            lastIndex = Math.Max(firstIndex, Math.Min(pointCount - 1, lastIndex));
            int firstVisible = Math.Max(0, (int)Math.Floor(firstIndex));
            int lastVisible = Math.Min(pointCount - 1, (int)Math.Ceiling(lastIndex));
            double visibleSamples = Math.Max(1, lastIndex - firstIndex + 1);
            bool hasRealTimes = pointTimes != null && pointTimes.Count == pointCount &&
                pointTimes.All(stamp => stamp > 0 && stamp != Int64.MinValue) &&
                pointTimes.Zip(pointTimes.Skip(1), (first, second) => second >= first).All(valid => valid);
            Func<double, double> timeAtIndex = index =>
            {
                int low = Math.Max(0, Math.Min(pointCount - 1, (int)Math.Floor(index)));
                int high = Math.Max(low, Math.Min(pointCount - 1, (int)Math.Ceiling(index)));
                return pointTimes[low] + (pointTimes[high] - (double)pointTimes[low]) * (index - Math.Floor(index));
            };
            Func<double, double> xForIndex = index =>
            {
                double fraction;
                if (hasRealTimes && lastIndex > firstIndex)
                {
                    double from = timeAtIndex(firstIndex);
                    double to = timeAtIndex(lastIndex);
                    fraction = (timeAtIndex(index) - from) / Math.Max(1.0, to - from);
                }
                else fraction = (index - firstIndex) / Math.Max(1.0, lastIndex - firstIndex);
                return left + Math.Max(0, Math.Min(1, fraction)) * (width - left - rightPadding);
            };
            var all = series.SelectMany(v => v).Where(value => !Double.IsNaN(value) && !Double.IsInfinity(value)).ToList();
            if (all.Count == 0) return;
            double min = all.Min(), max = all.Max();
            if (Math.Abs(max - min) < 0.000001) { max += 1; min -= 1; }
            var palette = new[] { new SolidColorBrush(Color.FromArgb(255, 33, 150, 243)), new SolidColorBrush(Color.FromArgb(255, 76, 175, 80)), new SolidColorBrush(Color.FromArgb(255, 255, 179, 0)) };
            var gridBrush = new SolidColorBrush(Color.FromArgb(255, 70, 70, 70));
            for (int tick = 0; tick <= 4; tick++)
            {
                double y = top + (height - top - bottom) * tick / 4.0;
                canvas.Children.Add(new Line {
                    X1 = left, X2 = width - rightPadding, Y1 = y, Y2 = y,
                    Stroke = gridBrush, StrokeThickness = scale
                });
                var axisLabel = new TextBlock {
                    Text = (max - (max - min) * tick / 4.0).ToString("0.0", CultureInfo.InvariantCulture),
                    Width = 38 * scale, Height = 14 * scale,
                    FontSize = AndroidDp.ToSp(9, fontScale), Tag = "AndroidSp:9",
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 211, 211, 211)),
                    TextAlignment = TextAlignment.Right,
                    TextTrimming = TextTrimming.CharacterEllipsis
                };
                Canvas.SetLeft(axisLabel, 1 * scale);
                Canvas.SetTop(axisLabel, y - 7 * scale);
                canvas.Children.Add(axisLabel);
            }
            var baseline = new Line { X1 = left, X2 = width - 4 * scale, Y1 = height - bottom, Y2 = height - bottom, Stroke = Muted, StrokeThickness = scale, Opacity = 0.55 };
            canvas.Children.Add(baseline);
            for (int s = 0; s < series.Count; s++)
            {
                var values = series[s];
                int count = values.Count;
                if (bars)
                {
                    double barWidth = Math.Max(1.0, ((width - left - rightPadding) / visibleSamples) * 0.72);
                    for (int i = firstVisible; i <= lastVisible && i < count; i++)
                    {
                        if (Double.IsNaN(values[i]) || Double.IsInfinity(values[i])) continue;
                        double y = top + (max - values[i]) / (max - min) * (height - top - bottom);
                        double x = xForIndex(i);
                        var bar = new Rectangle { Width = barWidth, Height = Math.Max(1, height - bottom - y), Fill = palette[s % palette.Length], Opacity = 0.85 };
                        Canvas.SetLeft(bar, x - barWidth / 2.0);
                        Canvas.SetTop(bar, y); canvas.Children.Add(bar);
                    }
                }
                else
                {
                    bool dense = visibleSamples > (width - left - rightPadding) / Math.Max(1, scale);
                    var line = new Polyline { Stroke = palette[s % palette.Length], StrokeThickness = (dense ? 4.4 : 2) * scale,
                        StrokeLineJoin = PenLineJoin.Round, StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round };
                    for (int i = firstVisible; i <= lastVisible && i < count; i++)
                    {
                        if (Double.IsNaN(values[i]) || Double.IsInfinity(values[i])) continue;
                        double x = xForIndex(i);
                        double y = top + (max - values[i]) / (max - min) * (height - top - bottom);
                        line.Points.Add(new Windows.Foundation.Point(x, y));
                        if (showPoints && !dense)
                        {
                            var dot = new Ellipse { Width = 4.4 * scale, Height = 4.4 * scale, Fill = palette[s % palette.Length] };
                            Canvas.SetLeft(dot, x - 2.2 * scale); Canvas.SetTop(dot, y - 2.2 * scale); canvas.Children.Add(dot);
                        }
                    }
                    canvas.Children.Add(line);
                }
            }
            int selectedSeriesIndex = selectedIndex < 0 ? -1 :
                series.FindIndex(values => selectedIndex < values.Count &&
                    !Double.IsNaN(values[selectedIndex]) && !Double.IsInfinity(values[selectedIndex]));
            if (selectedIndex >= firstVisible && selectedIndex <= lastVisible && selectedSeriesIndex >= 0)
            {
                var selectedSeries = series[selectedSeriesIndex];
                double x = xForIndex(selectedIndex);
                double y = top + (max - selectedSeries[selectedIndex]) / (max - min) * (height - top - bottom);
                var halo = new Rectangle { Width = 16 * scale, Height = height - top - bottom,
                    Fill = new SolidColorBrush(Color.FromArgb(75, 255, 59, 48)) };
                Canvas.SetLeft(halo, x - 8 * scale); Canvas.SetTop(halo, top); canvas.Children.Add(halo);
                canvas.Children.Add(new Line { X1 = x, X2 = x, Y1 = top, Y2 = height - bottom,
                    Stroke = new SolidColorBrush(Color.FromArgb(255, 255, 59, 48)), StrokeThickness = 2.5 * scale });
                var selectedDot = new Ellipse { Width = 14 * scale, Height = 14 * scale,
                    Fill = new SolidColorBrush(Color.FromArgb(255, 255, 59, 48)) };
                Canvas.SetLeft(selectedDot, x - 7 * scale); Canvas.SetTop(selectedDot, y - 7 * scale);
                canvas.Children.Add(selectedDot);
                var centerDot = new Ellipse { Width = 6 * scale, Height = 6 * scale,
                    Fill = new SolidColorBrush(Colors.White) };
                Canvas.SetLeft(centerDot, x - 3 * scale); Canvas.SetTop(centerDot, y - 3 * scale);
                canvas.Children.Add(centerDot);
            }
            string startLabel = (firstVisible + 1).ToString(CultureInfo.InvariantCulture);
            string endLabel = (lastVisible + 1).ToString(CultureInfo.InvariantCulture);
            if (hasRealTimes)
            {
                Func<double, string> formatStamp = stamp =>
                {
                    try
                    {
                        var time = stamp > 100000000000.0
                            ? DateTimeOffset.FromUnixTimeMilliseconds((long)stamp)
                            : DateTimeOffset.FromUnixTimeSeconds((long)stamp);
                        double firstStamp = timeAtIndex(firstIndex);
                        double lastStamp = timeAtIndex(lastIndex);
                        double oneDay = stamp > 100000000000.0 ? 86400000.0 : 86400.0;
                        return time.ToLocalTime().ToString(Math.Abs(lastStamp - firstStamp) >= oneDay
                            ? "dd.MM HH:mm" : "HH:mm:ss", CultureInfo.CurrentCulture);
                    }
                    catch { return ""; }
                };
                startLabel = formatStamp(timeAtIndex(firstIndex));
                endLabel = formatStamp(timeAtIndex(lastIndex));
            }
            var startAxis = new TextBlock { Text = startLabel, FontSize = AndroidDp.ToSp(9, fontScale),
                Foreground = new SolidColorBrush(Color.FromArgb(255, 211, 211, 211)) };
            var endAxis = new TextBlock { Text = endLabel, FontSize = AndroidDp.ToSp(9, fontScale),
                Foreground = new SolidColorBrush(Color.FromArgb(255, 211, 211, 211)), TextAlignment = TextAlignment.Right };
            Canvas.SetLeft(startAxis, left);
            Canvas.SetTop(startAxis, height - 14 * scale);
            Canvas.SetLeft(endAxis, width - rightPadding - 68 * scale);
            Canvas.SetTop(endAxis, height - 14 * scale);
            canvas.Children.Add(startAxis);
            canvas.Children.Add(endAxis);
            string zoomLabelText = "x" + (pointCount / visibleSamples).ToString("0.0", CultureInfo.InvariantCulture) +
                " · " + Math.Max(1, (int)Math.Round(visibleSamples)).ToString(CultureInfo.InvariantCulture) +
                "/" + pointCount.ToString(CultureInfo.InvariantCulture);
            var zoomLabel = new TextBlock { Text = zoomLabelText, FontSize = AndroidDp.ToSp(9, fontScale),
                Foreground = new SolidColorBrush(Color.FromArgb(255, 211, 211, 211)), TextAlignment = TextAlignment.Right };
            Canvas.SetLeft(zoomLabel, width - rightPadding - 78 * scale);
            Canvas.SetTop(zoomLabel, 12 * scale);
            canvas.Children.Add(zoomLabel);
        }

        private UIElement RenderCircularGauge(double value, double max, bool fill, IDictionary<string, object> config, double layoutScale)
        {
            // Android uses an 86dp fill gauge and an 82dp circular gauge.
            // Canvas geometry is authored in dp and converted here because the
            // page-wide scaler cannot transform Canvas.SetLeft/SetTop coordinates.
            double scale = layoutScale > 0 ? layoutScale : 1.0;
            var side = fill ? 86.0 : 82.0;
            var canvas = new Canvas { Width = side * scale, Height = side * scale, Tag = "AndroidDpScaled" };
            if (fill)
            {
                // Match Android FillGaugeWidgetRow: a dark circular well, a full
                // circleColor outline, and a translucent waveColor fill rising
                // from the bottom. The Android implementation uses a flat fill,
                // not an animated sine wave.
                object waveRaw;
                var waveColor = config.TryGetValue("waveColor", out waveRaw)
                    ? ParseColor(Convert.ToString(waveRaw))
                    : Color.FromArgb(255, 0, 188, 212);
                var baseCircle = new Ellipse {
                    Width = side * scale, Height = side * scale,
                    Fill = new SolidColorBrush(Color.FromArgb(255, 37, 37, 37))
                };
                canvas.Width = side * scale;
                canvas.Height = side * scale;
                canvas.Children.Add(baseCircle);

                double fillFraction = Math.Max(0, Math.Min(1, value / 100.0));
                object fillRingRaw;
                var fillRingColor = config.TryGetValue("circleColor", out fillRingRaw)
                    ? ParseColor(Convert.ToString(fillRingRaw))
                    : Colors.Cyan;
                var ring = new Ellipse {
                    Width = (side - 7.0) * scale,
                    Height = (side - 7.0) * scale,
                    Stroke = new SolidColorBrush(fillRingColor),
                    StrokeThickness = 7.0 * scale
                };
                Canvas.SetLeft(ring, 3.5 * scale);
                Canvas.SetTop(ring, 3.5 * scale);
                canvas.Children.Add(ring);

                double waterTop = side * (1.0 - fillFraction);
                double waterHeight = Math.Max(0, side - waterTop - 7.0);
                if (waterHeight > 0)
                {
                    var water = new Rectangle {
                        Width = (side - 14.0) * scale,
                        Height = waterHeight * scale,
                        Fill = new SolidColorBrush(Color.FromArgb(153, waveColor.R, waveColor.G, waveColor.B))
                    };
                    Canvas.SetLeft(water, 7.0 * scale);
                    Canvas.SetTop(water, waterTop * scale);
                    canvas.Children.Add(water);
                }

                var fillValueText = Text(Format(Math.Max(0, Math.Min(100, value))) + "%", 16, Primary, false);
                fillValueText.FontSize = AndroidDp.ToSp(16, FontScale);
                fillValueText.Tag = "AndroidSp:16";
                fillValueText.Width = side * scale;
                fillValueText.FontWeight = Windows.UI.Text.FontWeights.Bold;
                fillValueText.TextAlignment = TextAlignment.Center;
                Canvas.SetTop(fillValueText, side * 0.39 * scale);
                canvas.Children.Add(fillValueText);
                return canvas;
            }

            var ringKey = "color";
            object ringRaw; var ringColor = config.TryGetValue(ringKey, out ringRaw) ? ParseColor(Convert.ToString(ringRaw)) : Color.FromArgb(255, 208, 188, 255);
            double stroke = fill ? 7.0 : 20.0;
            object strokeRaw;
            double configuredStroke;
            if (!fill && config.TryGetValue("stroke", out strokeRaw) &&
                Double.TryParse(Convert.ToString(strokeRaw, CultureInfo.InvariantCulture),
                    NumberStyles.Any, CultureInfo.InvariantCulture, out configuredStroke) &&
                !Double.IsNaN(configuredStroke) && !Double.IsInfinity(configuredStroke))
                stroke = Math.Max(4.0, configuredStroke);
            var inset = stroke / 2.0;
            var trackSize = side - stroke;
            var track = new Ellipse { Width = trackSize * scale, Height = trackSize * scale, Stroke = new SolidColorBrush(Color.FromArgb(255, 85, 85, 85)), StrokeThickness = stroke * scale };
            Canvas.SetLeft(track, inset * scale); Canvas.SetTop(track, inset * scale); canvas.Children.Add(track);
            double fraction = Math.Max(0, Math.Min(1, value / Math.Max(0.0001, max)));
            double angle = fraction * 359.9;
            bool semicircle = !fill && Convert.ToString(config.ContainsKey("semicircle") ? config["semicircle"] : "0") == "1";
            double startAngle = semicircle ? 180.0 : -90.0;
            if (semicircle) angle = fraction * 179.9;
            double cx = side / 2.0, cy = side / 2.0, radius = (side - inset * 2) / 2.0;
            double radians = (startAngle + angle) * Math.PI / 180.0;
            var end = new Windows.Foundation.Point((cx + radius * Math.Cos(radians)) * scale, (cy + radius * Math.Sin(radians)) * scale);
            var startRadians = startAngle * Math.PI / 180.0;
            var figure = new PathFigure { StartPoint = new Windows.Foundation.Point((cx + radius * Math.Cos(startRadians)) * scale, (cy + radius * Math.Sin(startRadians)) * scale), IsClosed = false };
            figure.Segments.Add(new ArcSegment { Point = end, Size = new Windows.Foundation.Size(radius * scale, radius * scale), IsLargeArc = angle > 180, SweepDirection = SweepDirection.Clockwise });
            var geometry = new PathGeometry(); geometry.Figures.Add(figure);
            var arc = new Windows.UI.Xaml.Shapes.Path { Data = geometry, Stroke = new SolidColorBrush(ringColor), StrokeThickness = track.StrokeThickness, StrokeStartLineCap = PenLineCap.Flat, StrokeEndLineCap = PenLineCap.Flat };
            canvas.Children.Add(arc);
            var valueText = Text(Format(value), 16, Primary, false);
            valueText.FontSize = AndroidDp.ToSp(16, FontScale);
            valueText.Tag = "AndroidSp:16";
            valueText.Width = side * scale; valueText.TextAlignment = TextAlignment.Center;
            Canvas.SetTop(valueText, side * 0.39 * scale); canvas.Children.Add(valueText);
            return canvas;
        }

        private static Color ParseColor(string raw)
        {
            string value = (raw ?? "").Trim();
            if (value.StartsWith("#")) value = value.Substring(1);
            uint number;
            if (UInt32.TryParse(value, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out number))
            {
                if (value.Length == 6) return Color.FromArgb(255, (byte)(number >> 16), (byte)(number >> 8), (byte)number);
                if (value.Length == 8) return Color.FromArgb((byte)(number >> 24), (byte)(number >> 16), (byte)(number >> 8), (byte)number);
            }
            switch (value.ToLowerInvariant())
            {
                case "red": return Colors.Red;
                case "green": return Colors.Green;
                case "blue": return Colors.Blue;
                case "yellow": return Colors.Yellow;
                case "orange": return Colors.Orange;
                case "cyan": return Colors.Cyan;
                case "white": return Colors.White;
                case "black": return Colors.Black;
                case "magenta": return Colors.Magenta;
                case "aqua": return Colors.Cyan;
                case "fuchsia": return Colors.Magenta;
                case "lime": return Colors.Lime;
                case "purple": return Colors.Purple;
                case "teal": return Colors.Teal;
                case "navy": return Colors.Navy;
                case "olive": return Colors.Olive;
                case "maroon": return Colors.Maroon;
                case "silver": return Colors.Silver;
                case "gray": return Colors.Gray;
                case "grey": return Colors.Gray;
                case "darkgray": return Colors.DarkGray;
                case "darkgrey": return Colors.DarkGray;
                case "lightgray": return Colors.LightGray;
                case "lightgrey": return Colors.LightGray;
                case "transparent": return Color.FromArgb(0, 0, 0, 0);
                default: return Color.FromArgb(255, 144, 202, 249);
            }
        }

        private static Brush WidgetValueBrush(IDictionary<string, object> config, double value, string statusColor)
        {
            object raw;
            string selected = null;
            double selectedLevel = Double.NegativeInfinity;
            if (config.TryGetValue("color", out raw))
            {
                var thresholds = raw as JArray;
                if (thresholds != null)
                {
                    foreach (var item in thresholds.OfType<JObject>())
                    {
                        double level;
                        if (Double.TryParse(Convert.ToString(item["level"], CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out level)
                            && level <= value && level >= selectedLevel)
                        { selectedLevel = level; selected = Convert.ToString(item["value"]); }
                    }
                }
                else selected = Convert.ToString(raw);
            }
            Brush configuredBrush = new SolidColorBrush(Color.FromArgb(255, 144, 202, 249));
            if (!String.IsNullOrWhiteSpace(selected))
            {
                // Android Color.parseColor accepts only its supported named colors
                // and #RRGGBB/#AARRGGBB forms; do not let the broader renderer
                // parser silently accept extra names such as "orange" here.
                Color thresholdColor;
                if (TryParseAndroidWidgetColor(selected, out thresholdColor))
                    configuredBrush = new SolidColorBrush(thresholdColor);
            }
            return String.IsNullOrWhiteSpace(statusColor)
                ? configuredBrush : WidgetStatusBrush(statusColor, configuredBrush);
        }

        private static Brush WidgetStatusBrush(string raw, Brush fallback = null)
        {
            string value = (raw ?? "").Trim();
            switch (value.ToLowerInvariant())
            {
                case "orange": return new SolidColorBrush(Color.FromArgb(255, 255, 152, 0));
                case "red": return new SolidColorBrush(Color.FromArgb(255, 244, 67, 54));
                case "green": return new SolidColorBrush(Color.FromArgb(255, 76, 175, 80));
            }

            // Android widgetStatusColor() falls back to the configured sensor
            // threshold color when Color.parseColor() rejects the metadata value.
            Color parsed;
            if (TryParseAndroidWidgetColor(value, out parsed))
                return new SolidColorBrush(parsed);
            return fallback ?? new SolidColorBrush(Color.FromArgb(255, 176, 176, 176));
        }

        private static bool TryParseAndroidWidgetColor(string raw, out Color color)
        {
            color = Color.FromArgb(255, 144, 202, 249);
            string value = (raw ?? "").Trim();
            string hex = value.StartsWith("#") ? value.Substring(1) : value;
            uint number;
            if ((hex.Length == 6 || hex.Length == 8) &&
                UInt32.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out number))
            {
                if (hex.Length == 6)
                    color = Color.FromArgb(255, (byte)(number >> 16), (byte)(number >> 8), (byte)number);
                else
                    color = Color.FromArgb((byte)(number >> 24), (byte)(number >> 16), (byte)(number >> 8), (byte)number);
                return true;
            }

            switch (value.ToLowerInvariant())
            {
                case "aqua": case "cyan": color = Colors.Cyan; return true;
                case "black": color = Colors.Black; return true;
                case "blue": color = Colors.Blue; return true;
                case "darkgray": case "darkgrey": color = Colors.DarkGray; return true;
                case "fuchsia": case "magenta": color = Colors.Magenta; return true;
                case "gray": case "grey": color = Colors.Gray; return true;
                case "green": color = Colors.Green; return true;
                case "lightgray": case "lightgrey": color = Colors.LightGray; return true;
                case "lime": color = Colors.Lime; return true;
                case "maroon": color = Colors.Maroon; return true;
                case "navy": color = Colors.Navy; return true;
                case "olive": color = Colors.Olive; return true;
                case "purple": color = Colors.Purple; return true;
                case "red": color = Colors.Red; return true;
                case "silver": color = Colors.Silver; return true;
                case "teal": color = Colors.Teal; return true;
                case "white": color = Colors.White; return true;
                case "yellow": color = Colors.Yellow; return true;
                default: return false;
            }
        }

        private TextBlock IconText(string value, double size, Brush brush, bool wrap)
        {
            // Android renders these glyphs through label(), so they are SP text,
            // not fixed dp geometry. Keep them on the shared text-scale contract.
            return new TextBlock { Text = value, FontSize = AndroidDp.ToSp(size, FontScale), Tag = "AndroidSp:" + size.ToString(CultureInfo.InvariantCulture),
                Foreground = brush,
                TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, Margin = new Thickness(0, 1, 0, 1) };
        }

        private TextBlock Text(string value, double size, Brush brush, bool wrap)
        {
            return new TextBlock { Text = value, FontSize = AndroidDp.ToSp(size, FontScale), Tag = "AndroidSp:" + size.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Foreground = brush,
                TextWrapping = wrap ? TextWrapping.Wrap : TextWrapping.NoWrap, Margin = new Thickness(0, 1, 0, 1) };
        }

        private Button ActionButton(string caption)
        {
            var content = new Border {
                CornerRadius = new CornerRadius(20),
                Background = Accent,
                Padding = new Thickness(Scaled(16), Scaled(8), Scaled(16), Scaled(8)),
                Child = new TextBlock {
                    Text = caption,
                    Foreground = new SolidColorBrush(Color.FromArgb(255, 56, 30, 114)),
                    FontSize = AndroidDp.ToSp(14, FontScale), Tag = "AndroidSp:14",
                    VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center
                }
            };
            return new Button {
                Content = content,
                Background = new SolidColorBrush(Color.FromArgb(0, 0, 0, 0)),
                Padding = new Thickness(0),
                BorderThickness = new Thickness(0),
                MinHeight = Scaled(40),
                MinWidth = 0
            };
        }

        private static bool IsOn(string value)
        {
            var v = (value ?? "").Trim().ToLowerInvariant();
            return v == "1" || v == "true" || v == "on" || v == "включено";
        }

        private static string Format(double value)
        {
            return value.ToString("0.##", CultureInfo.InvariantCulture);
        }

        private static IEnumerable<T> TakeLastCompat<T>(IEnumerable<T> source, int count) { return source.Skip(Math.Max(0, source.Count() - count)); }

        private static List<string> ReadOptions(IDictionary<string, object> config)
        {
            object raw;
            var result = new List<string>();
            if (config.TryGetValue("options", out raw))
            {
                var list = raw as Newtonsoft.Json.Linq.JArray;
                if (list != null) foreach (var item in list) result.Add(Convert.ToString(item));
            }
            return result;
        }
    }
}

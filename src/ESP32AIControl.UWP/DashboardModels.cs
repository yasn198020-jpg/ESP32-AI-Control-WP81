using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Windows.Networking;
using Windows.Networking.Sockets;
using Windows.Storage;
using Windows.Storage.Streams;
using ESP32AIControl.UWP.Core.Marfa;

namespace ESP32AIControl.UWP
{
    /// <summary>UWP-compatible atomic replacement for files in LocalFolder.</summary>
    public static class UwpFileOperations
    {
        public static void ReplaceFile(string sourcePath, string destinationPath)
        {
            Task.Run(async () =>
            {
                StorageFile source = await StorageFile.GetFileFromPathAsync(sourcePath);
                StorageFile destination = await StorageFile.GetFileFromPathAsync(destinationPath);
                await source.MoveAndReplaceAsync(destination);
            }).GetAwaiter().GetResult();
        }
    }

    // Platform-neutral dashboard state. It deliberately contains no Lumia-specific sizing.
    public sealed class DeviceModel
    {
        public string Id { get; set; }
        public string Name { get; set; }
        public bool Online { get; set; }
        public ObservableCollection<WidgetModel> Widgets { get; set; }

        public DeviceModel()
        {
            Id = "";
            Name = "";
            Widgets = new ObservableCollection<WidgetModel>();
        }
    }

    public sealed class WidgetModel
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Type { get; set; }
        public string DefinitionName { get; set; }
        public string Value { get; set; }
        public string Unit { get; set; }
        public string Page { get; set; }
        public int Order { get; set; }
        public long LastUpdatedUnixMs { get; set; }
        public string ConfigJson { get; set; }
        public string CommandState { get; set; }
        public string CommandId { get; set; }
        public string ExpectedCommandValue { get; set; }
        public string StatusInfo { get; set; }
        public string StatusColor { get; set; }
        public string StatusTopic { get; set; }

        public WidgetModel()
        {
            Id = ""; Title = ""; Type = "VALUE"; DefinitionName = "";
            Value = ""; Unit = ""; Page = ""; ConfigJson = "{}"; CommandState = ""; CommandId = ""; ExpectedCommandValue = ""; StatusInfo = ""; StatusColor = ""; StatusTopic = "";
        }

        public string EffectiveDefinition
        {
            get
            {
                if (!String.IsNullOrWhiteSpace(DefinitionName)) return DefinitionName.Trim().ToLowerInvariant();
                switch ((Type ?? "").Trim().ToUpperInvariant())
                {
                    case "INPUT": return "input";
                    case "BUTTON": return "button";
                    case "TOGGLE": return "toggle";
                    case "STATUS": return "status";
                    default: return "anydata";
                }
            }
        }

        public IDictionary<string, object> ReadConfig()
        {
            try { return JsonConvert.DeserializeObject<Dictionary<string, object>>(ConfigJson ?? "{}") ?? new Dictionary<string, object>(); }
            catch { return new Dictionary<string, object>(); }
        }

        public double ConfigNumber(string key, double fallback)
        {
            object raw;
            double value;
            if (ReadConfig().TryGetValue(key, out raw) &&
                Double.TryParse(Convert.ToString(raw, CultureInfo.InvariantCulture), NumberStyles.Any, CultureInfo.InvariantCulture, out value))
                return value;
            return fallback;
        }
    }

    public sealed class DashboardSnapshot
    {
        public ObservableCollection<DeviceModel> Devices { get; private set; }
        public DashboardSnapshot() { Devices = new ObservableCollection<DeviceModel>(); }
    }
}


namespace ESP32AIControl.UWP
{
    // MQTT 3.1.1 transport used by the UWP application. The implementation is
    // deliberately independent of the UI so the same runtime serves phone and PC.
    public sealed class MqttConnectionSettings
    {
        public string Host { get; set; }
        public int Port { get; set; }
        public string Prefix { get; set; }
        public string Username { get; set; }
        public string Password { get; set; }
        public bool UseTls { get; set; }

        public MqttConnectionSettings()
        {
            Host = ""; Port = 1883; Prefix = "IoTManager";
            Username = ""; Password = ""; UseTls = false;
        }
    }

    public sealed class MqttDeviceService : IDisposable
    {
        private readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);
        private readonly object _stateLock = new object();
        private StreamSocket _socket;
        private DataReader _reader;
        private DataWriter _writer;
        private CancellationTokenSource _lifetime;
        private MqttConnectionSettings _settings;
        private readonly Dictionary<string, DeviceModel> _devices =
            new Dictionary<string, DeviceModel>(StringComparer.Ordinal);
        private sealed class PendingCommand
        {
            public string Id;
            public string ExpectedStatus;
        }
        private readonly Dictionary<string, PendingCommand> _pendingCommands =
            new Dictionary<string, PendingCommand>(StringComparer.Ordinal);
        // Serialize command publication per globally unique widget ID.
        private readonly Dictionary<string, SemaphoreSlim> _commandPublishGates =
            new Dictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        private long _commandCancellationVersion;
        private long _helloDiscoveryVersion;
        private ushort _packetId;
        private readonly object _publishAckLock = new object();
        private readonly Dictionary<ushort, TaskCompletionSource<bool>> _pendingPublishAcks =
            new Dictionary<ushort, TaskCompletionSource<bool>>();
        private readonly Dictionary<string, long> _lastDeviceMessageAt =
            new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly Dictionary<string, Tuple<string, long, string>> _lastStatusEvents =
            new Dictionary<string, Tuple<string, long, string>>(StringComparer.Ordinal);
        private readonly Dictionary<string, Tuple<string, string, string>> _pendingWidgetMetadata =
            new Dictionary<string, Tuple<string, string, string>>(StringComparer.Ordinal);
        private Task _runTask = Task.CompletedTask;
        private bool _connected;
        private bool _disposed;
        private const string DashboardSnapshotFileName = "mqtt-dashboard-snapshot.json";
        private const string DashboardSnapshotBackupFileName = "mqtt-dashboard-snapshot.json.bak";
        private DateTimeOffset _lastSnapshotPersistAt = DateTimeOffset.MinValue;
        private bool _snapshotPrimaryInvalid;
        private const int DashboardSnapshotMaxChars = 1500000;
        private const int CommandTimeoutMs = 5000;
        private const int CommandResultVisibleMs = 2000;
        private const int CommandFailureVisibleMs = 5000;

        public MqttDeviceService()
        {
            LoadPersistedSnapshot();
        }

        /// <summary>
        /// Removes a widget from this app's local MQTT inventory only.
        /// No MQTT command is sent to the ESP32. STATUS/EVENT packets cannot
        /// recreate the record; a later CONFIG packet registers it again.
        /// </summary>
        public bool RemoveWidgetLocally(string deviceId, string widgetId)
        {
            if (String.IsNullOrWhiteSpace(deviceId) || String.IsNullOrWhiteSpace(widgetId))
                return false;

            lock (_stateLock)
            {
                DeviceModel device;
                if (!_devices.TryGetValue(deviceId, out device))
                    return false;
                var widget = device.Widgets.FirstOrDefault(item =>
                    String.Equals(item.Id, widgetId, StringComparison.Ordinal));
                if (widget == null) return false;

                device.Widgets.Remove(widget);
                _pendingCommands.Remove(deviceId + "/" + widgetId);
                _lastStatusEvents.Remove(deviceId + "/" + widgetId);
                _pendingWidgetMetadata.Remove(deviceId + "\u001F" + widgetId);
                PublishSnapshotLocked(true);
                return true;
            }
        }

        public IList<DeviceModel> GetSnapshot()
        {
            lock (_stateLock) return CloneDevices(_devices.Values);
        }

        private static IList<DeviceModel> CloneDevices(
            IEnumerable<DeviceModel> devices, bool includeCommandState = true)
        {
            return (devices ?? Enumerable.Empty<DeviceModel>()).Where(d => d != null)
                .Select(d => new DeviceModel {
                    Id = d.Id ?? "", Name = d.Name ?? "", Online = d.Online,
                    Widgets = new ObservableCollection<WidgetModel>((d.Widgets ?? new ObservableCollection<WidgetModel>())
                        .Where(w => w != null).Select(w => new WidgetModel {
                            Id=w.Id ?? "", Title=w.Title ?? "", Type=w.Type ?? "STATUS",
                            DefinitionName=w.DefinitionName ?? "", Value=w.Value ?? "", Unit=w.Unit ?? "",
                            Page=w.Page ?? "", Order=w.Order, LastUpdatedUnixMs=w.LastUpdatedUnixMs,
                            ConfigJson=w.ConfigJson ?? "{}",
                            CommandState=includeCommandState ? (w.CommandState ?? "") : "",
                            CommandId=includeCommandState ? (w.CommandId ?? "") : "",
                            ExpectedCommandValue=includeCommandState ? (w.ExpectedCommandValue ?? "") : "",
                            StatusInfo=w.StatusInfo ?? "", StatusColor=w.StatusColor ?? "",
                            StatusTopic=w.StatusTopic ?? ""
                        }))
                }).ToList();
        }

        private static WidgetModel CloneWidget(WidgetModel widget)
        {
            return new WidgetModel {
                Id = widget.Id ?? "", Title = widget.Title ?? "", Type = widget.Type ?? "STATUS",
                DefinitionName = widget.DefinitionName ?? "", Value = widget.Value ?? "", Unit = widget.Unit ?? "",
                Page = widget.Page ?? "", Order = widget.Order, LastUpdatedUnixMs = widget.LastUpdatedUnixMs,
                ConfigJson = widget.ConfigJson ?? "{}", CommandState = widget.CommandState ?? "",
                CommandId = widget.CommandId ?? "", ExpectedCommandValue = widget.ExpectedCommandValue ?? "",
                StatusInfo = widget.StatusInfo ?? "", StatusColor = widget.StatusColor ?? "",
                StatusTopic = widget.StatusTopic ?? ""
            };
        }

        private void PublishWidgetChangedLocked(DeviceModel device, WidgetModel widget)
        {
            PersistSnapshotLocked();
            var handler = WidgetChanged;
            if (handler != null)
                handler(device.Id, device.Online, CloneWidget(widget));
        }

        private void LoadPersistedSnapshot()
        {
            string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, DashboardSnapshotFileName);
            string backup = Path.Combine(ApplicationData.Current.LocalFolder.Path, DashboardSnapshotBackupFileName);
            foreach (string candidate in new[] { path, backup })
            {
                if (!File.Exists(candidate)) continue;
                try
                {
                    var loaded = JsonConvert.DeserializeObject<List<DeviceModel>>(File.ReadAllText(candidate, Encoding.UTF8));
                    if (loaded == null || loaded.Count > 200) throw new InvalidDataException("Invalid cached device count.");
                    foreach (var device in loaded)
                    {
                        if (device == null || String.IsNullOrWhiteSpace(device.Id)) continue;
                        device.Online = false;
                        if (device.Widgets == null) device.Widgets = new ObservableCollection<WidgetModel>();
                        device.Widgets = new ObservableCollection<WidgetModel>(device.Widgets.Where(w => w != null));
                        foreach (var widget in device.Widgets)
                        {
                            widget.CommandState = "";
                            widget.CommandId = "";
                            widget.ExpectedCommandValue = "";
                        }
                        _devices[device.Id] = device;
                    }
                    WriteLog("MQTT: восстановлен локальный снимок: " + _devices.Count + " устройств (показаны OFFLINE до ответа ESP32).");
                    return;
                }
                catch (Exception ex)
                {
                    if (String.Equals(candidate, path, StringComparison.OrdinalIgnoreCase))
                        _snapshotPrimaryInvalid = true;
                    WriteLog("MQTT: не удалось прочитать локальный снимок " + Path.GetFileName(candidate) + ": " + ex.Message);
                }
            }
        }

        private void PersistSnapshotLocked(bool force = false)
        {
            var now = DateTimeOffset.UtcNow;
            if (!force && now - _lastSnapshotPersistAt < TimeSpan.FromSeconds(3)) return;
            try
            {
                // Persist the dashboard data, but never restore an in-flight command as pending.
                string json = JsonConvert.SerializeObject(CloneDevices(_devices.Values, includeCommandState: false));
                if (json.Length > DashboardSnapshotMaxChars)
                {
                    WriteLog("MQTT: локальный снимок слишком велик; предыдущая сохранённая копия оставлена без изменений.");
                    return;
                }
                string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, DashboardSnapshotFileName);
                string backup = Path.Combine(ApplicationData.Current.LocalFolder.Path, DashboardSnapshotBackupFileName);
                string temp = path + ".tmp";
                File.WriteAllText(temp, json, new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    // Do not overwrite a known-good backup with a corrupt
                    // primary that was just recovered from that backup.
                    if (!_snapshotPrimaryInvalid) File.Copy(path, backup, true);
                    UwpFileOperations.ReplaceFile(temp, path);
                }
                else File.Move(temp, path);
                _snapshotPrimaryInvalid = false;
                _lastSnapshotPersistAt = now;
            }
            catch (Exception ex) { WriteLog("MQTT: ошибка сохранения локального снимка: " + ex.Message); }
        }

        public event Action<bool> ConnectionChanged;
        // Raised only after the broker has acknowledged our subscription and
        // the receive loop is running. App-to-app protocols must start here,
        // not at CONNACK, or their first packets can be sent before SUBSCRIBE.
        public event Action SubscriptionsReady;
        public event Action<string> Log;
        public event Action<IList<DeviceModel>> DevicesChanged;
        public event Action<string, bool, WidgetModel> WidgetChanged;
        // Reserved app-to-app history protocol. Service packets are intercepted before device parsing.
        public event Action<string, string, string, bool> HistorySyncMessage;

        public async Task<bool> PublishHistorySyncMessageAsync(string installationId, string messageType, string payload)
        {
            if (!IsConnected || String.IsNullOrWhiteSpace(installationId) ||
                !System.Text.RegularExpressions.Regex.IsMatch(installationId,
                    @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[1-5][0-9a-fA-F]{3}-[89aAbB][0-9a-fA-F]{3}-[0-9a-fA-F]{12}$") ||
                !(new[] { "period_request", "chunk", "ack", "complete", "cancel" })
                    .Contains(messageType ?? "", StringComparer.Ordinal)) return false;
            JObject envelope;
            try { envelope = JObject.Parse(payload ?? "{}"); } catch { envelope = new JObject(); }
            string sender = (string)envelope["installationId"] ?? "unknown";
            string target = (string)envelope["targetInstallationId"] ?? "broadcast";
            string request = (string)envelope["requestId"] ?? "";
            string index = envelope["chunkIndex"] == null ? "-" : Convert.ToString(envelope["chunkIndex"]);
            WriteLog("HISTORY_SYNC TX type=" + messageType + " from=" + sender + " to=" + target +
                " request=" + request + " index=" + index);
            return await PublishAsync("/" + _settings.Prefix + "/_marfa/history/v1/" +
                installationId.ToLowerInvariant() + "/" + messageType, payload ?? "{}");
        }

        public bool IsConnected { get { lock (_stateLock) return _connected; } }

        public async Task StartAsync(MqttConnectionSettings settings)
        {
            if (settings == null) throw new ArgumentNullException("settings");
            if (String.IsNullOrWhiteSpace(settings.Host)) throw new ArgumentException("Не указан адрес MQTT-брокера.");
            if (String.IsNullOrWhiteSpace(settings.Prefix)) throw new ArgumentException("Не указан MQTT prefix.");
            if (settings.Port < 1 || settings.Port > 65535) throw new ArgumentOutOfRangeException("Port");

            var previousRun = _runTask;
            Stop();
            try { await previousRun; } catch { }
            string cleanHost = settings.Host.Trim();
            bool tls = settings.UseTls;
            if (cleanHost.StartsWith("mqtts://", StringComparison.OrdinalIgnoreCase)) { cleanHost = cleanHost.Substring(8); tls = true; }
            else if (cleanHost.StartsWith("mqtt://", StringComparison.OrdinalIgnoreCase)) cleanHost = cleanHost.Substring(7);
            else if (cleanHost.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase)) cleanHost = cleanHost.Substring(6);
            else if (cleanHost.StartsWith("ssl://", StringComparison.OrdinalIgnoreCase)) { cleanHost = cleanHost.Substring(6); tls = true; }
            _settings = new MqttConnectionSettings {
                Host = cleanHost.TrimEnd('/'), Port = settings.Port,
                Prefix = settings.Prefix.Trim().Trim('/'),
                Username = settings.Username ?? "", Password = settings.Password ?? "",
                UseTls = tls
            };
            _lifetime = new CancellationTokenSource();
            var token = _lifetime.Token;
            _runTask = Task.Run(() => ConnectionLoopAsync(token));
        }

        public void Stop()
        {
            if (_lifetime != null) { _lifetime.Cancel(); _lifetime.Dispose(); _lifetime = null; }
            CloseSocket();
            SetConnected(false);
        }

        public void CancelPendingCommands()
        {
            lock (_stateLock)
            {
                _commandCancellationVersion++;
                foreach (var entry in _pendingCommands.ToList())
                {
                    int separator = entry.Key.LastIndexOf('/');
                    if (separator <= 0) continue;
                    string deviceId = entry.Key.Substring(0, separator);
                    string widgetId = entry.Key.Substring(separator + 1);
                    DeviceModel device;
                    if (_devices.TryGetValue(deviceId, out device))
                    {
                        var widget = device.Widgets.FirstOrDefault(x =>
                            String.Equals(x.Id, widgetId, StringComparison.Ordinal));
                        if (widget != null && String.Equals(widget.CommandId, entry.Value.Id, StringComparison.Ordinal))
                        {
                            widget.CommandState = "CANCELLED";
                            ScheduleCommandStateClear(deviceId, widgetId, entry.Value.Id, CommandFailureVisibleMs);
                        }
                    }
                }
                _pendingCommands.Clear();
                PublishSnapshotLocked();
            }
        }

        public async Task<bool> SendControlAsync(string deviceId, string widgetId, string value)
        {
            return await SendControlWithIdAsync(deviceId, widgetId, value) != null;
        }

        public async Task<string> SendControlWithIdAsync(string deviceId, string widgetId, string value,
            bool resetChartOnDate = true)
        {
            if (String.IsNullOrWhiteSpace(widgetId)) return null;
            SemaphoreSlim publishGate;
            long cancellationVersion;
            lock (_stateLock)
            {
                cancellationVersion = _commandCancellationVersion;
                if (!_commandPublishGates.TryGetValue(widgetId, out publishGate))
                {
                    publishGate = new SemaphoreSlim(1, 1);
                    _commandPublishGates.Add(widgetId, publishGate);
                }
            }
            await publishGate.WaitAsync();
            try
            {
                return await SendControlWithIdCoreAsync(deviceId, widgetId, value, cancellationVersion, resetChartOnDate);
            }
            finally
            {
                publishGate.Release();
            }
        }

        private async Task<string> SendControlWithIdCoreAsync(string deviceId, string widgetId, string value, long cancellationVersion, bool resetChartOnDate)
        {
            if (!IsConnected || String.IsNullOrWhiteSpace(deviceId) || String.IsNullOrWhiteSpace(widgetId))
                return null;
            string key = deviceId + "/" + widgetId;
            string commandId = Guid.NewGuid().ToString("N");
            lock (_stateLock)
            {
                if (cancellationVersion != _commandCancellationVersion) return null;
                DeviceModel device;
                if (!_devices.TryGetValue(deviceId, out device)) return null;
                var widget = device.Widgets.FirstOrDefault(x => x.Id == widgetId);
                if (widget == null) return null;
                // Match Android AppRuntime.sendWidgetCommandInternal(): only
                // writable IoTManager controls may receive /control publishes.
                string widgetType = (widget.Type ?? "").Trim().ToUpperInvariant();
                if (widgetType != "TOGGLE" && widgetType != "BUTTON" && widgetType != "INPUT")
                    return null;
                // Android treats IoTManager widget IDs as globally unique and
                // supersedes any older pending command for that widget ID.
                var superseded = _pendingCommands.Keys
                    .Where(existingKey => existingKey.EndsWith("/" + widgetId, StringComparison.Ordinal))
                    .ToList();
                foreach (var existingKey in superseded)
                {
                    _pendingCommands.Remove(existingKey);
                    var split = existingKey.Split('/');
                    if (split.Length >= 2)
                    {
                        string oldDeviceId = String.Join("/", split.Take(split.Length - 1));
                        DeviceModel oldDevice;
                        if (_devices.TryGetValue(oldDeviceId, out oldDevice))
                        {
                            var oldWidget = oldDevice.Widgets.FirstOrDefault(x => x.Id == widgetId);
                            if (oldWidget != null)
                            {
                                oldWidget.CommandState = "SEND_FAILED";
                                ScheduleCommandStateClear(oldDeviceId, widgetId, oldWidget.CommandId, CommandFailureVisibleMs);
                            }
                        }
                    }
                }
                // IoTManager creates a companion inputDate widget named
                // "<chart-id>-date". Selecting a date starts a new history query:
                // clear only that chart before publishing so old/local points cannot
                // masquerade as the newly selected day.
                if (resetChartOnDate &&
                    String.Equals(widget.EffectiveDefinition, "inputdate", StringComparison.OrdinalIgnoreCase) &&
                    widgetId.EndsWith("-date", StringComparison.OrdinalIgnoreCase))
                {
                    string chartId = widgetId.Substring(0, widgetId.Length - 5);
                    var chartWidget = device.Widgets.FirstOrDefault(x =>
                        String.Equals(x.Id, chartId, StringComparison.Ordinal));
                    if (chartWidget != null && IsChartWidgetModel(chartWidget))
                    {
                        chartWidget.Value = new JObject { ["maxCount"] = 0, ["status"] = new JArray() }.ToString(Formatting.None);
                        chartWidget.LastUpdatedUnixMs = NextWidgetUpdateTimestamp(chartWidget);
                    }
                }
                widget.CommandState = "PENDING";
                widget.CommandId = commandId;
                widget.ExpectedCommandValue = value ?? "";
                _pendingCommands[key] = new PendingCommand { Id = commandId, ExpectedStatus = ExpectedStatusValue(widget, value) };
                PublishSnapshotLocked();
            }
            // Stop may arrive after ticket registration but before the socket write.
            // Re-check the generation immediately before starting the PUBLISH.
            lock (_stateLock)
            {
                if (cancellationVersion != _commandCancellationVersion)
                {
                    PendingCommand cancelled;
                    if (_pendingCommands.TryGetValue(key, out cancelled) && cancelled.Id == commandId)
                    {
                        _pendingCommands.Remove(key);
                        DeviceModel cancelledDevice;
                        if (_devices.TryGetValue(deviceId, out cancelledDevice))
                        {
                            var cancelledWidget = cancelledDevice.Widgets.FirstOrDefault(x => x.Id == widgetId);
                            if (cancelledWidget != null)
                            {
                                cancelledWidget.CommandState = "CANCELLED";
                                ScheduleCommandStateClear(deviceId, widgetId, commandId, CommandFailureVisibleMs);
                            }
                        }
                        PublishSnapshotLocked();
                    }
                    return null;
                }
            }
            // Android starts the acknowledgement timeout when the command is
            // registered, before attempting the network publish.
            _ = Task.Run(async () =>
            {
                await Task.Delay(CommandTimeoutMs);
                lock (_stateLock)
                {
                    PendingCommand pending;
                    if (_pendingCommands.TryGetValue(key, out pending) && pending.Id == commandId)
                    {
                        _pendingCommands.Remove(key);
                        DeviceModel timeoutDevice;
                        if (_devices.TryGetValue(deviceId, out timeoutDevice))
                        {
                            var timeoutWidget = timeoutDevice.Widgets.FirstOrDefault(x => x.Id == widgetId);
                            if (timeoutWidget != null)
                            {
                                timeoutWidget.CommandState = "TIMED_OUT";
                                ScheduleCommandStateClear(deviceId, widgetId, commandId, CommandFailureVisibleMs);
                            }
                            // Android marks an MQTT device offline when its command
                            // receives no matching STATUS acknowledgement.
                            timeoutDevice.Online = false;
                        }
                        PublishSnapshotLocked();
                    }
                }
            });
            var payload = JsonConvert.SerializeObject(new { status = value ?? "" });
            bool sent = await PublishAsync("/" + _settings.Prefix + "/" + deviceId + "/" + widgetId + "/control", payload, cancellationVersion);
            if (!sent)
            {
                lock (_stateLock)
                {
                    PendingCommand pending;
                    if (_pendingCommands.TryGetValue(key, out pending) && pending.Id == commandId)
                    {
                        _pendingCommands.Remove(key);
                        DeviceModel failedDevice;
                        if (_devices.TryGetValue(deviceId, out failedDevice))
                        {
                            var widget = failedDevice.Widgets.FirstOrDefault(x => x.Id == widgetId);
                            if (widget != null)
                            {
                                widget.CommandState = "SEND_FAILED";
                                ScheduleCommandStateClear(deviceId, widgetId, commandId, CommandFailureVisibleMs);
                            }
                        }
                        PublishSnapshotLocked();
                    }
                }
                return null;
            }
            return commandId;
        }

        private void ScheduleCommandStateClear(string deviceId, string widgetId, string commandId, int delayMs)
        {
            if (String.IsNullOrEmpty(commandId)) return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(delayMs);
                lock (_stateLock)
                {
                    DeviceModel device;
                    if (!_devices.TryGetValue(deviceId, out device)) return;
                    var widget = device.Widgets.FirstOrDefault(x =>
                        String.Equals(x.Id, widgetId, StringComparison.Ordinal));
                    if (widget == null ||
                        !String.Equals(widget.CommandId, commandId, StringComparison.Ordinal) ||
                        String.Equals(widget.CommandState, "PENDING", StringComparison.OrdinalIgnoreCase))
                        return;
                    widget.CommandState = "";
                    widget.CommandId = "";
                    widget.ExpectedCommandValue = "";
                    PublishSnapshotLocked();
                }
            });
        }

        private static long NextWidgetUpdateTimestamp(WidgetModel widget)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return widget != null && now <= widget.LastUpdatedUnixMs
                ? widget.LastUpdatedUnixMs + 1 : now;
        }

        private static double ConfigDouble(IDictionary<string, object> config, string key, double fallback)
        {
            object raw;
            double parsed;
            if (!config.TryGetValue(key, out raw)) return fallback;
            string text = Convert.ToString(raw, CultureInfo.InvariantCulture);
            if (Double.TryParse(text, NumberStyles.Any, CultureInfo.InvariantCulture, out parsed) &&
                !Double.IsNaN(parsed) && !Double.IsInfinity(parsed)) return parsed;
            return fallback;
        }

        public static bool IsChartWidgetModel(WidgetModel widget)
        {
            if (widget == null) return false;
            string definition = widget.EffectiveDefinition ?? "";
            if (definition.StartsWith("chart", StringComparison.OrdinalIgnoreCase)) return true;
            var config = widget.ReadConfig();
            object configuredWidget;
            return config.TryGetValue("widget", out configuredWidget) &&
                String.Equals(Convert.ToString(configuredWidget, CultureInfo.InvariantCulture),
                    "chart", StringComparison.OrdinalIgnoreCase);
        }

        // IoTManager sends each history file as a separate STATUS packet for
        // the same chart ID. Merge those packets by their Unix x timestamp;
        // replacing Value with the last packet loses all earlier files.
        private static string MergeChartStatusPayload(string currentPayload, string incomingPayload)
        {
            JObject incoming;
            try { incoming = JObject.Parse(incomingPayload ?? "{}"); }
            catch { return incomingPayload ?? ""; }
            var incomingStatus = incoming["status"] as JArray;
            if (incomingStatus == null) return incomingPayload ?? "";

            int incomingMaxCount = (int?)incoming["maxCount"] ?? -1;
            if (incomingMaxCount == 0 || incomingStatus.Count == 0)
                return incoming.ToString(Formatting.None);

            JObject current = null;
            try { current = JObject.Parse(currentPayload ?? "{}"); } catch { }
            var currentStatus = current == null ? null : current["status"] as JArray;
            int currentMaxCount = current == null ? -1 : (int?)current["maxCount"] ?? -1;
            if (currentStatus == null || currentStatus.Count == 0 || currentMaxCount == 0)
                return incoming.ToString(Formatting.None);

            var points = new SortedDictionary<long, JObject>();
            Action<JArray> addPoints = array =>
            {
                foreach (var item in array.OfType<JObject>())
                {
                    long timestamp;
                    if (!Int64.TryParse(Convert.ToString(item["x"], CultureInfo.InvariantCulture),
                        NumberStyles.Integer, CultureInfo.InvariantCulture, out timestamp))
                        continue;
                    JObject existing;
                    if (!points.TryGetValue(timestamp, out existing))
                    {
                        points[timestamp] = (JObject)item.DeepClone();
                        continue;
                    }
                    // If files overlap at a boundary, preserve all series values
                    // from both copies rather than duplicating the x coordinate.
                    foreach (var property in item.Properties())
                        if (property.Name != "x") existing[property.Name] = property.Value.DeepClone();
                }
            };
            addPoints(currentStatus);
            addPoints(incomingStatus);

            const int maxRetainedPoints = 600;
            var merged = new JArray(points.Values.Skip(Math.Max(0, points.Count - maxRetainedPoints))
                .Select(point => (JToken)point));
            var result = (JObject)incoming.DeepClone();
            result["status"] = merged;
            return result.ToString(Formatting.None);
        }

        private static string ExpectedStatusValue(WidgetModel widget, string requested)
        {
            float value;
            if (!Single.TryParse((requested ?? "").Trim().Replace(',', '.'), NumberStyles.Any,
                CultureInfo.InvariantCulture, out value)) return requested ?? "";
            var config = widget.ReadConfig();
            int digits = (int)ConfigDouble(config, "round", -1);

            Func<float, float> round = input =>
            {
                if (digits < 0 || digits > 6) return input;
                double scaled = (double)input * Math.Pow(10.0, digits);
                double rounded = scaled >= 0.0 ? Math.Floor(scaled + 0.5) : Math.Ceiling(scaled - 0.5);
                return (float)(rounded / Math.Pow(10.0, digits));
            };
            value = round(value);
            value *= (float)ConfigDouble(config, "multiply", 1.0);
            value += (float)ConfigDouble(config, "plus", 0.0);
            object mapRaw;
            string map = config.TryGetValue("map", out mapRaw) ? Convert.ToString(mapRaw, CultureInfo.InvariantCulture) : "";
            var mapValues = (map ?? "").Split(',').Select(x => { long n; return Int64.TryParse(x.Trim(), out n) ? (long?)n : null; }).Where(x => x.HasValue).Select(x => x.Value).ToArray();
            if (mapValues.Length == 4 && mapValues[0] != mapValues[1])
            {
                long x = (long)value;
                value = (float)((x - mapValues[0]) * (mapValues[3] - mapValues[2]) / (mapValues[1] - mapValues[0]) + mapValues[2]);
            }
            return round(value).ToString(CultureInfo.InvariantCulture);
        }

        private static bool ValuesMatch(string expected, string actual)
        {
            decimal left, right;
            if (Decimal.TryParse((expected ?? "").Trim().Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out left) &&
                Decimal.TryParse((actual ?? "").Trim().Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out right))
                return left == right;
            return String.Equals((expected ?? "").Trim(), (actual ?? "").Trim(), StringComparison.Ordinal);
        }

        public async Task<bool> SendHelloAsync()
        {
            if (!IsConnected) return false;
            return await PublishAsync("/" + _settings.Prefix, "HELLO");
        }

        private async Task ConnectionLoopAsync(CancellationToken token)
        {
            var delay = 2000;
            while (!token.IsCancellationRequested)
            {
                try
                {
                    await OpenConnectionAsync(token);
                    delay = 2000;
                    SetConnected(true);
                    WriteLog("MQTT: соединение установлено.");
                    ushort subscribePacketId;
                    await SendPacketAsync(0x82, BuildSubscribe("/" + _settings.Prefix + "/#", out subscribePacketId), token);
                    await WaitForSubscribeAckAsync(subscribePacketId, token);
                    using (var session = CancellationTokenSource.CreateLinkedTokenSource(token))
                    {
                        // Start the receive loop before the first QoS 1 publish.
                        // PublishAsync waits for PUBACK, which can only be consumed
                        // by ReadLoopAsync.
                        var readLoop = ReadLoopAsync(session.Token);
                        var keepAlive = KeepAliveLoopAsync(session.Token);
                        var helloWatchdog = PeriodicHelloLoopAsync(session.Token);
                        try
                        {
                            await PublishAsync("/" + _settings.Prefix, "HELLO");
                            SubscriptionsReady?.Invoke();
                            await readLoop;
                        }
                        finally
                        {
                            session.Cancel();
                            try { await readLoop; } catch { }
                            try { await keepAlive; } catch { }
                            try { await helloWatchdog; } catch { }
                        }
                    }
                }
                catch (OperationCanceledException) { break; }
                catch (Exception ex) { WriteLog("MQTT: " + ex.Message); }
                finally
                {
                    SetConnected(false);
                    CloseSocket();
                }
                if (!token.IsCancellationRequested)
                {
                    WriteLog("MQTT: повторное подключение через " + (delay / 1000) + " с.");
                    try { await Task.Delay(delay, token); } catch (OperationCanceledException) { break; }
                    delay = Math.Min(delay * 2, 30000);
                }
            }
        }

        private async Task OpenConnectionAsync(CancellationToken token)
        {
            CloseSocket();
            _socket = new StreamSocket();
            var protection = _settings.UseTls ? SocketProtectionLevel.Tls12 : SocketProtectionLevel.PlainSocket;
            await _socket.ConnectAsync(new HostName(_settings.Host), _settings.Port.ToString(), protection);
            _reader = new DataReader(_socket.InputStream) { InputStreamOptions = InputStreamOptions.None };
            _writer = new DataWriter(_socket.OutputStream) { UnicodeEncoding = Windows.Storage.Streams.UnicodeEncoding.Utf8 };
            var connect = BuildConnect();
            await SendPacketAsync(0x10, connect, token);
            var response = await ReadPacketAsync(token);
            if (response == null || response.Length < 4 || (response[0] >> 4) != 2 || response[3] != 0)
                throw new InvalidOperationException("Брокер отклонил MQTT CONNECT.");
        }

        private byte[] BuildConnect()
        {
            var body = new List<byte>();
            AddString(body, "MQTT"); body.Add(4);
            byte flags = 0x02;
            if (!String.IsNullOrEmpty(_settings.Username) || !String.IsNullOrEmpty(_settings.Password)) flags |= 0x80;
            if (!String.IsNullOrEmpty(_settings.Password)) flags |= 0x40;
            body.Add(flags); body.Add(0); body.Add(45);
            AddString(body, "ESP32AIControl-UWP-" + Guid.NewGuid().ToString("N").Substring(0, 12));
            if ((flags & 0x80) != 0) AddString(body, _settings.Username);
            if ((flags & 0x40) != 0) AddString(body, _settings.Password);
            return body.ToArray();
        }

        private byte[] BuildSubscribe(string topic, out ushort packetId)
        {
            packetId = NextPacketId();
            var body = new List<byte>();
            body.Add((byte)(packetId >> 8)); body.Add((byte)packetId);
            AddString(body, topic); body.Add(1);
            return body.ToArray();
        }

        private async Task WaitForSubscribeAckAsync(ushort expectedPacketId, CancellationToken token)
        {
            // SUBACK must be consumed before HELLO and before the normal receive
            // loop starts. Retained PUBLISH packets may arrive around SUBACK, so
            // process them here rather than dropping them during the handshake.
            while (!token.IsCancellationRequested)
            {
                var packet = await ReadPacketAsync(token);
                if (packet == null || packet.Length == 0)
                    throw new InvalidOperationException("MQTT broker closed connection during SUBSCRIBE.");
                int type = packet[0] >> 4;
                if (type == 3)
                {
                    await HandlePublishAsync(packet, token);
                    continue;
                }
                if (type == 9)
                {
                    int offset = 1;
                    int remaining = 0, multiplier = 1, digit;
                    do
                    {
                        if (offset >= packet.Length) throw new InvalidOperationException("Malformed MQTT SUBACK.");
                        digit = packet[offset++];
                        remaining += (digit & 127) * multiplier;
                        multiplier *= 128;
                    } while ((digit & 128) != 0 && offset < packet.Length);
                    if (remaining < 3 || offset + remaining > packet.Length)
                        throw new InvalidOperationException("Malformed MQTT SUBACK.");
                    ushort packetId = (ushort)((packet[offset] << 8) | packet[offset + 1]);
                    if (packetId != expectedPacketId)
                        throw new InvalidOperationException("Unexpected MQTT SUBACK packet identifier.");
                    if (packet[offset + 2] == 0x80)
                        throw new InvalidOperationException("MQTT SUBSCRIBE was rejected by broker.");
                    return;
                }
                if (type == 13) continue;
                throw new InvalidOperationException("Unexpected MQTT packet during SUBSCRIBE handshake: " + type);
            }
            token.ThrowIfCancellationRequested();
        }

        private ushort NextPacketId()
        {
            lock (_stateLock)
            {
                unchecked { _packetId++; }
                if (_packetId == 0) _packetId = 1;
                return _packetId;
            }
        }

        private async Task ReadLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                var packet = await ReadPacketAsync(token);
                if (packet == null || packet.Length == 0) throw new InvalidOperationException("MQTT broker closed connection.");
                int type = packet[0] >> 4;
                if (type == 3) await HandlePublishAsync(packet, token);
                else if (type == 4) HandlePublishAck(packet);
                else if (type == 13)
                {
                    int bodyOffset, bodyLength;
                    ValidateFixedPacket(packet, 13, 0, out bodyOffset, out bodyLength);
                    if (bodyLength != 0) throw new InvalidOperationException("Malformed MQTT PINGRESP.");
                }
                else if (type == 14)
                {
                    int bodyOffset, bodyLength;
                    ValidateFixedPacket(packet, 14, 0, out bodyOffset, out bodyLength);
                    throw new InvalidOperationException("MQTT broker sent DISCONNECT.");
                }
                else throw new InvalidOperationException("Unexpected MQTT packet from broker: " + type);
            }
        }

        private async Task KeepAliveLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(25000, token);
                await SendPacketAsync(0xC0, new byte[0], token);
            }
        }

        private async Task PeriodicHelloLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromHours(2), token);
                if (!token.IsCancellationRequested && IsConnected)
                    await PublishAsync("/" + _settings.Prefix, "HELLO");
            }
        }

        private async Task<byte[]> ReadPacketAsync(CancellationToken token)
        {
            if (_reader == null) throw new InvalidOperationException("MQTT input stream is closed.");
            if (await _reader.LoadAsync(1) != 1) return null;
            byte header = _reader.ReadByte();
            int remaining = 0, multiplier = 1, encoded;
            var lengthBytes = new List<byte>();
            do
            {
                if (await _reader.LoadAsync(1) != 1) throw new InvalidOperationException("MQTT packet length truncated.");
                encoded = _reader.ReadByte();
                lengthBytes.Add((byte)encoded);
                remaining += (encoded & 127) * multiplier;
                multiplier *= 128;
                if (multiplier > 128 * 128 * 128 * 128) throw new InvalidOperationException("Invalid MQTT packet length.");
            } while ((encoded & 128) != 0);
            if (remaining > 1024 * 1024) throw new InvalidOperationException("MQTT packet exceeds 1 MB.");
            if (remaining > 0 && await _reader.LoadAsync((uint)remaining) < remaining)
                throw new InvalidOperationException("MQTT packet payload truncated.");
            var result = new byte[1 + lengthBytes.Count + remaining];
            result[0] = header;
            lengthBytes.CopyTo(result, 1);
            if (remaining > 0)
            {
                var body = new byte[remaining];
                _reader.ReadBytes(body);
                System.Buffer.BlockCopy(body, 0, result, 1 + lengthBytes.Count, remaining);
            }
            return result;
        }

        private static void ValidateFixedPacket(byte[] packet, int expectedType, int expectedFlags,
            out int bodyOffset, out int bodyLength)
        {
            bodyOffset = 0;
            bodyLength = 0;
            if (packet == null || packet.Length < 2 || (packet[0] >> 4) != expectedType ||
                (packet[0] & 0x0F) != expectedFlags)
                throw new InvalidOperationException("Malformed MQTT control packet.");
            int offset = 1, multiplier = 1, remaining = 0, digit, count = 0;
            do
            {
                if (offset >= packet.Length || count++ >= 4)
                    throw new InvalidOperationException("Malformed MQTT remaining length.");
                digit = packet[offset++];
                remaining += (digit & 0x7F) * multiplier;
                multiplier *= 128;
            } while ((digit & 0x80) != 0);
            if (remaining != packet.Length - offset)
                throw new InvalidOperationException("MQTT packet length does not match payload.");
            bodyOffset = offset;
            bodyLength = remaining;
        }

        private async Task HandlePublishAsync(byte[] packet, CancellationToken token)
        {
            if (packet == null || packet.Length < 2 || (packet[0] >> 4) != 3)
                throw new InvalidOperationException("Malformed MQTT PUBLISH packet.");
            int qos = (packet[0] >> 1) & 3;
            bool duplicate = (packet[0] & 0x08) != 0;
            if (qos == 2 || qos == 3)
                throw new InvalidOperationException("Unsupported MQTT PUBLISH QoS: " + qos);
            if (qos == 0 && duplicate)
                throw new InvalidOperationException("MQTT PUBLISH QoS 0 cannot set DUP.");

            int offset, remaining;
            ValidateFixedPacket(packet, 3, packet[0] & 0x0F, out offset, out remaining);
            if (remaining < 2) throw new InvalidOperationException("MQTT PUBLISH has no topic.");
            int topicLength = (packet[offset++] << 8) | packet[offset++];
            remaining -= 2;
            if (topicLength == 0 || topicLength > remaining)
                throw new InvalidOperationException("Invalid MQTT PUBLISH topic length.");
            string topic = Encoding.UTF8.GetString(packet, offset, topicLength);
            offset += topicLength;
            remaining -= topicLength;
            if (topic.IndexOfAny(new[] { '+', '#' }) >= 0)
                throw new InvalidOperationException("MQTT PUBLISH topic contains wildcard characters.");

            ushort id = 0;
            if (qos == 1)
            {
                if (remaining < 2) throw new InvalidOperationException("MQTT QoS 1 PUBLISH has no packet identifier.");
                id = (ushort)((packet[offset++] << 8) | packet[offset++]);
                remaining -= 2;
                if (id == 0) throw new InvalidOperationException("MQTT PUBLISH packet identifier cannot be zero.");
            }

            string payload = Encoding.UTF8.GetString(packet, offset, remaining);
            bool retained = (packet[0] & 0x01) != 0;
            ProcessMessage(topic, payload, retained);
            if (qos == 1)
                await SendPacketAsync(0x40, new byte[] { (byte)(id >> 8), (byte)id }, token);
        }

        private void ProcessMessage(string topic, string payload, bool retained = false)
        {
            string root = "/" + _settings.Prefix;
            string historyRoot = root + "/_marfa/history/v1";
            if (String.Equals(topic, historyRoot, StringComparison.Ordinal) ||
                topic.StartsWith(historyRoot + "/", StringComparison.Ordinal))
            {
                string[] serviceParts = topic.Substring(historyRoot.Length).Trim('/').Split('/');
                string peerId = serviceParts.Length > 0 ? serviceParts[0] : "";
                string messageType = serviceParts.Length > 1 ? serviceParts[1] : "";
                bool validPeer = System.Text.RegularExpressions.Regex.IsMatch(peerId,
                    @"^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[1-5][0-9a-fA-F]{3}-[89aAbB][0-9a-fA-F]{3}-[0-9a-fA-F]{12}$");
                bool validType = new[] { "period_request", "chunk", "ack", "complete", "cancel" }
                    .Contains(messageType, StringComparer.Ordinal);
                if (serviceParts.Length == 2 && validPeer && validType && !retained)
                {
                    try
                    {
                        JObject envelope = JObject.Parse(payload ?? "{}");
                        if ((int?)envelope["protocolVersion"] == 1 &&
                            String.Equals((string)envelope["installationId"], peerId, StringComparison.OrdinalIgnoreCase))
                        {
                            string target = (string)envelope["targetInstallationId"] ?? "broadcast";
                            string request = (string)envelope["requestId"] ?? "";
                            string index = envelope["chunkIndex"] == null ? "-" : Convert.ToString(envelope["chunkIndex"]);
                            WriteLog("HISTORY_SYNC RX type=" + messageType + " from=" + peerId.ToLowerInvariant() +
                                " to=" + target + " request=" + request + " index=" + index);
                            HistorySyncMessage?.Invoke(peerId.ToLowerInvariant(), messageType, payload, retained);
                        }
                    }
                    catch { WriteLog("HISTORY_SYNC: некорректный служебный пакет проигнорирован."); }
                }
                else if (retained) WriteLog("HISTORY_SYNC: retained пакет проигнорирован.");
                else WriteLog("HISTORY_SYNC: некорректная служебная тема проигнорирована.");
                return;
            }
            if (String.Equals(topic.TrimEnd('/'), root, StringComparison.OrdinalIgnoreCase) &&
                String.Equals(payload.Trim(), "HELLO", StringComparison.OrdinalIgnoreCase))
            {
                // A shared HELLO starts a discovery window. Devices that answer
                // with any MQTT traffic are marked online; silent devices are
                // marked offline after the same 60-second grace period as Android.
                List<string> known;
                long discoveryStartedAt;
                long discoveryVersion;
                lock (_stateLock)
                {
                    known = _devices.Keys.ToList();
                    discoveryStartedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    discoveryVersion = ++_helloDiscoveryVersion;
                }
                // Android keeps each device in its current state during the
                // 60-second HELLO response window. A newer HELLO restarts that
                // window; only the latest discovery round may mark silent
                // devices offline.
                Task.Run(async () =>
                {
                    await Task.Delay(TimeSpan.FromSeconds(60));
                    lock (_stateLock)
                    {
                        if (discoveryVersion != _helloDiscoveryVersion) return;
                        foreach (var id in known)
                        {
                            long last;
                            if (!_lastDeviceMessageAt.TryGetValue(id, out last) ||
                                last < discoveryStartedAt)
                            {
                                DeviceModel device;
                                if (_devices.TryGetValue(id, out device)) device.Online = false;
                            }
                        }
                        PublishSnapshotLocked();
                    }
                });
                return;
            }
            if (!topic.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase)) return;
            string[] parts = topic.Substring(root.Length).Trim('/').Split('/');
            if (parts.Length < 2) return;
            string deviceId = parts[0];
            lock (_stateLock)
            {
                DeviceModel device;
                string leaf = parts[parts.Length - 1];
                bool deviceCreated = false;
                if (!_devices.TryGetValue(deviceId, out device))
                {
                    device = new DeviceModel { Id = deviceId, Name = deviceId, Online = false };
                    _devices.Add(deviceId, device);
                    deviceCreated = true;
                }
                bool wasOnline = device.Online;
                bool widgetBelongsToSourceDevice = true;
                WidgetModel changedWidget = null;
                try
                {
                    JObject json = null;
                    if (payload.TrimStart().StartsWith("{"))
                    {
                        // Android keeps processing /status as its raw payload when
                        // JSONObject parsing fails. A malformed JSON-looking value
                        // must not abort the ordinary text-status path on WP10.
                        try { json = JObject.Parse(payload); }
                        catch
                        {
                            // Android treats malformed EVENT JSON as an invalid
                            // event, but falls back to raw text for STATUS/STATE.
                            if (leaf == "event") throw;
                            json = null;
                        }
                    }
                    if (leaf == "status" && parts.Length >= 3 && json != null &&
                        json["info"] != null && json["status"] == null && json["val"] == null &&
                        json.Properties().All(p => p.Name == "info" || p.Name == "color" || p.Name == "topic"))
                    {
                        string metadataWidgetId = parts[parts.Length - 2];
                        string metadataKey = deviceId + "\u001F" + metadataWidgetId;
                        string info = ((string)json["info"] ?? "").Trim();
                        string color = ((string)json["color"] ?? "").Trim();
                        string metadataTopic = ((string)json["topic"] ?? "").Trim();
                        var metadata = Tuple.Create(info, color, metadataTopic);
                        var metadataWidget = device.Widgets.FirstOrDefault(x => x.Id == metadataWidgetId);
                        bool snapshotChanged = !wasOnline;
                        if (metadataWidget == null)
                        {
                            Tuple<string, string, string> previousMetadata;
                            if (!_pendingWidgetMetadata.TryGetValue(metadataKey, out previousMetadata) ||
                                previousMetadata.Item1 != info ||
                                previousMetadata.Item2 != color ||
                                previousMetadata.Item3 != metadataTopic)
                                _pendingWidgetMetadata[metadataKey] = metadata;
                        }
                        else if (metadataWidget.StatusInfo != info ||
                                 metadataWidget.StatusColor != color ||
                                 metadataWidget.StatusTopic != metadataTopic)
                        {
                            metadataWidget.StatusInfo = info;
                            metadataWidget.StatusColor = color;
                            metadataWidget.StatusTopic = metadataTopic;
                            snapshotChanged = true;
                        }
                        if (snapshotChanged) PublishSnapshotLocked();
                        return;
                    }
                    if (leaf == "config" && parts.Length == 2 && json != null)
                    {
                        string configTopic = (string)json["topic"] ?? "";
                        string widgetId = configTopic.Trim('/').Split('/').LastOrDefault();
                        if (String.IsNullOrWhiteSpace(widgetId)) return;
                        var widget = device.Widgets.FirstOrDefault(x => x.Id == widgetId);
                        if (widget == null) { widget = new WidgetModel { Id = widgetId }; device.Widgets.Add(widget); }
                        string widgetType = (string)json["widget"] ?? "status";
                        string normalizedType = widgetType.Trim().ToLowerInvariant();
                        string descr = ((string)json["descr"] ?? "").Trim();
                        string label = ((string)json["label"] ?? "").Trim();
                        string name = ((string)json["name"] ?? "").Trim();
                        widget.Title = !String.IsNullOrWhiteSpace(descr) ? descr :
                            (!String.IsNullOrWhiteSpace(label) ? label :
                            (!String.IsNullOrWhiteSpace(name) ? name : widgetId));
                        widget.Type = normalizedType == "toggle" ? "TOGGLE" :
                            (normalizedType == "button" || normalizedType == "vbtn" || normalizedType == "btn") ? "BUTTON" :
                            (normalizedType.StartsWith("input") || new[] { "text", "number", "slider", "range", "rangeservo", "select" }.Contains(normalizedType)) ? "INPUT" :
                            (normalizedType.StartsWith("anydata") || normalizedType.StartsWith("chart") ||
                             new[] { "value", "fillgauge", "progressline", "progress-line", "progressround", "progress-round" }.Contains(normalizedType)) ? "VALUE" : "STATUS";
                        widget.DefinitionName = name.Length == 0 ? widgetType : name;
                        widget.Page = ((string)json["page"] ?? "").Trim();
                        int order = 0;
                        JToken orderToken = json["order"];
                        if (orderToken != null) Int32.TryParse(orderToken.ToString(), out order);
                        widget.Order = order;
                        widget.ConfigJson = json.ToString(Formatting.None);
                        widget.Unit = ((string)json["after"] ?? "").Trim();
                        string metadataKey = deviceId + "\u001F" + widgetId;
                        Tuple<string, string, string> pendingMetadata;
                        if (_pendingWidgetMetadata.TryGetValue(metadataKey, out pendingMetadata))
                        {
                            widget.StatusInfo = pendingMetadata.Item1;
                            widget.StatusColor = pendingMetadata.Item2;
                            widget.StatusTopic = pendingMetadata.Item3;
                            _pendingWidgetMetadata.Remove(metadataKey);
                        }
                    }
                    else if ((leaf == "status" || leaf == "event") && parts.Length >= 3)
                    {
                        // Do not turn retained STATUS/EVENT snapshots into a fresh
                        // LastUpdated timestamp. MainPage's history sampler must only
                        // see timestamps produced by live telemetry.
                        if (retained) return;
                        device.Online = true;
                        _lastDeviceMessageAt[deviceId] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        string widgetId = leaf == "event" && json != null
                            ? ((string)json["id"] ?? parts[parts.Length - 2]) : parts[parts.Length - 2];
                        string value = "";
                        var widget = device.Widgets.FirstOrDefault(x => x.Id == widgetId);
                        JToken token = json == null ? null : json[leaf == "event" ? "val" : "status"];
                        // Keep the complete MQTT JSON whenever STATUS contains an array.
                        // Chart widgets need the root object with its "status" array and
                        // x/y1/y2/y3 fields. Extracting token.ToString() would keep only the
                        // array, so DashboardRenderer's JObject.Parse would fail. This also
                        // works when the chart's CONFIG arrives after its first STATUS packet.
                        if (leaf == "status" && json != null && json["status"] is JArray)
                            value = payload;
                        else if (token != null)
                            value = token.Type == JTokenType.String ? (string)token : token.ToString(Formatting.None);
                        else
                            value = payload;
                        if (leaf == "event")
                        {
                            string eventKey = deviceId + "/" + widgetId;
                            Tuple<string, long, string> previous;
                            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            if (_lastStatusEvents.TryGetValue(eventKey, out previous) &&
                                previous.Item1 == "status" && previous.Item2 <= now &&
                                now - previous.Item2 <= 750 &&
                                String.Equals(previous.Item3, value, StringComparison.Ordinal))
                                return;
                            _lastStatusEvents[eventKey] = Tuple.Create("event", now, value);
                        }
                        else
                        {
                            string statusKey = deviceId + "/" + widgetId;
                            _lastStatusEvents[statusKey] = Tuple.Create("status", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), value);
                        }
                        // Android DeviceRepository.onStatusWithResult() can route
                        // STATUS from the publishing device to the configured widget
                        // that owns the globally unique pending command ID.
                        if (widget == null && leaf == "status")
                        {
                            var pendingEntry = _pendingCommands.FirstOrDefault(entry =>
                                entry.Key.EndsWith("/" + widgetId, StringComparison.Ordinal));
                            if (pendingEntry.Value != null)
                            {
                                int separator = pendingEntry.Key.LastIndexOf('/');
                                string pendingDeviceId = separator > 0
                                    ? pendingEntry.Key.Substring(0, separator) : "";
                                DeviceModel pendingDevice;
                                if (!String.IsNullOrEmpty(pendingDeviceId) &&
                                    _devices.TryGetValue(pendingDeviceId, out pendingDevice))
                                {
                                    var pendingWidget = pendingDevice.Widgets.FirstOrDefault(x =>
                                        String.Equals(x.Id, widgetId, StringComparison.Ordinal));
                                    if (pendingWidget != null)
                                    {
                                        pendingDevice.Online = true;
                                        widget = pendingWidget;
                                        widgetBelongsToSourceDevice = false;
                                    }
                                }
                            }
                        }
                        // Android ignores STATUS/EVENT for unregistered widgets.
                        // Do not create a temporary widget when neither the source
                        // device nor the pending command's device owns this widget.
                        if (widget == null)
                        {
                            if (!wasOnline) PublishSnapshotLocked();
                            return;
                        }
                        if (leaf == "status" && json != null && json["status"] is JArray &&
                            IsChartWidgetModel(widget))
                        {
                            value = MergeChartStatusPayload(widget.Value, value);
                        }
                        widget.Value = value;
                        widget.LastUpdatedUnixMs = NextWidgetUpdateTimestamp(widget);
                        changedWidget = widget;
                        if (leaf == "status")
                        {
                            PendingCommand pending = null;
                            string pendingKey = deviceId + "/" + widgetId;
                            string matchedPendingKey = pendingKey;
                            if (!_pendingCommands.TryGetValue(pendingKey, out pending))
                            {
                                // Android DeviceRepository keys pending commands by
                                // globally unique widget ID, not by the publishing
                                // device. Preserve that contract if firmware reports
                                // the STATUS under a different device topic.
                                var candidate = _pendingCommands.FirstOrDefault(entry =>
                                    entry.Key.EndsWith("/" + widgetId, StringComparison.Ordinal));
                                matchedPendingKey = candidate.Key;
                                pending = candidate.Value;
                            }
                            // Android routes retained STATUS through the same
                            // acknowledgement check as a live STATUS packet.
                            if (pending != null && ValuesMatch(pending.ExpectedStatus, value))
                            {
                                // STATUS has no wire-level command ID. This local
                                // ticket prevents cross-command UI completion, but
                                // cannot distinguish a late same-value STATUS from
                                // the acknowledgement of a newer identical request.
                                _pendingCommands.Remove(matchedPendingKey);
                                int separator = matchedPendingKey.LastIndexOf('/');
                                string commandDeviceId = separator > 0
                                    ? matchedPendingKey.Substring(0, separator) : deviceId;
                                DeviceModel commandDevice;
                                if (_devices.TryGetValue(commandDeviceId, out commandDevice))
                                {
                                    var commandWidget = commandDevice.Widgets.FirstOrDefault(x =>
                                        String.Equals(x.Id, widgetId, StringComparison.Ordinal));
                                    if (commandWidget != null)
                                    {
                                        commandWidget.CommandState = "CONFIRMED";
                                        commandWidget.CommandId = pending.Id;
                                        commandWidget.Value = value;
                                        commandWidget.LastUpdatedUnixMs = NextWidgetUpdateTimestamp(commandWidget);
                                        if (!Object.ReferenceEquals(commandDevice, device))
                                            widgetBelongsToSourceDevice = false;
                                        ScheduleCommandStateClear(commandDeviceId, widgetId, pending.Id, CommandResultVisibleMs);
                                    }
                                }
                            }
                        }
                    }
                    else if (leaf == "state" && parts.Length == 2)
                    {
                        // A retained Last-Will/state packet may be obsolete after
                        // a broker restart; it must not open or close a live interval.
                        if (retained) return;
                        _lastDeviceMessageAt[deviceId] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        string state = json == null ? payload.Trim().Trim('"') : ((string)json["status"] ?? payload);
                        device.Online = !String.Equals(state, "offline", StringComparison.OrdinalIgnoreCase);
                        if (!device.Online)
                        {
                            device.Online = wasOnline;
                            // Retained Last-Will messages can be stale after a broker restart.
                            // Give the device 60 seconds to produce fresh traffic before
                            // accepting the offline state.
                            long observedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            Task.Run(async () =>
                            {
                                await Task.Delay(TimeSpan.FromSeconds(60));
                                lock (_stateLock)
                                {
                                    long last;
                                    DeviceModel current;
                                    if (_devices.TryGetValue(deviceId, out current) &&
                                        _lastDeviceMessageAt.TryGetValue(deviceId, out last) &&
                                        last <= observedAt)
                                    {
                                        current.Online = false;
                                        PublishSnapshotLocked();
                                    }
                                }
                            });
                        }
                    }
                }
                catch (Exception ex) { WriteLog("MQTT parse " + topic + ": " + ex.Message); }
                if (changedWidget != null && !deviceCreated && wasOnline &&
                    widgetBelongsToSourceDevice)
                    PublishWidgetChangedLocked(device, changedWidget);
                else
                    PublishSnapshotLocked();
            }
        }

        private async Task<bool> PublishAsync(string topic, string payload, long? commandCancellationVersion = null)
        {
            if (!IsConnected || _lifetime == null) return false;
            var body = new List<byte>();
            AddString(body, topic);
            ushort packetId = NextPacketId();
            var acknowledgement = new TaskCompletionSource<bool>();
            lock (_publishAckLock) _pendingPublishAcks[packetId] = acknowledgement;
            // MQTT 3.1.1 QoS 1 PUBLISH: packet identifier precedes payload.
            body.Add((byte)(packetId >> 8));
            body.Add((byte)packetId);
            body.AddRange(Encoding.UTF8.GetBytes(payload ?? ""));
            try
            {
                var token = _lifetime.Token;
                await SendPacketAsync(0x32, body.ToArray(), token, commandCancellationVersion);
                var completed = await Task.WhenAny(acknowledgement.Task, Task.Delay(TimeSpan.FromSeconds(5), token));
                if (completed != acknowledgement.Task)
                    throw new TimeoutException("MQTT PUBACK timeout for packet " + packetId);
                return await acknowledgement.Task;
            }
            catch (Exception ex) { WriteLog("MQTT publish: " + ex.Message); return false; }
            finally
            {
                lock (_publishAckLock) _pendingPublishAcks.Remove(packetId);
            }
        }

        private void HandlePublishAck(byte[] packet)
        {
            int offset, length;
            ValidateFixedPacket(packet, 4, 0, out offset, out length);
            if (length != 2) throw new InvalidOperationException("Malformed MQTT PUBACK.");
            ushort packetId = (ushort)((packet[offset] << 8) | packet[offset + 1]);
            if (packetId == 0) throw new InvalidOperationException("MQTT PUBACK packet identifier cannot be zero.");
            TaskCompletionSource<bool> completion;
            lock (_publishAckLock) _pendingPublishAcks.TryGetValue(packetId, out completion);
            if (completion != null) completion.TrySetResult(true);
        }

        private async Task SendPacketAsync(byte header, byte[] body, CancellationToken token, long? commandCancellationVersion = null)
        {
            await _writeLock.WaitAsync(token);
            try
            {
                // The command can be cancelled while waiting behind another MQTT
                // packet. Check again only after owning the wire-write gate.
                if (commandCancellationVersion.HasValue)
                {
                    lock (_stateLock)
                        if (commandCancellationVersion.Value != _commandCancellationVersion)
                            throw new OperationCanceledException("MQTT command cancelled before wire publish.");
                }
                if (_writer == null) throw new InvalidOperationException("MQTT output stream is closed.");
                var packet = new List<byte> { header };
                int length = body == null ? 0 : body.Length;
                do { int digit = length % 128; length /= 128; if (length > 0) digit |= 128; packet.Add((byte)digit); } while (length > 0);
                if (body != null) packet.AddRange(body);
                _writer.WriteBytes(packet.ToArray());
                await _writer.StoreAsync();
                await _writer.FlushAsync();
            }
            finally { _writeLock.Release(); }
        }

        private static void AddString(List<byte> target, string value)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(value ?? "");
            target.Add((byte)(bytes.Length >> 8)); target.Add((byte)bytes.Length); target.AddRange(bytes);
        }

        private void SetConnected(bool value)
        {
            bool changed;
            lock (_stateLock)
            {
                changed = _connected != value;
                _connected = value;
                if (changed && !value)
                {
                    // Invalidate calls queued behind a per-widget publish gate;
                    // they must not leak into a later reconnected MQTT session.
                    _commandCancellationVersion++;
                    foreach (var device in _devices.Values) device.Online = false;

                    // An in-flight command cannot be safely resumed across a
                    // broken MQTT session: a later STATUS may be delayed or
                    // replayed and the protocol carries no command correlation ID.
                    // Fail pending UI tickets now; reconnect traffic remains
                    // telemetry only for those commands.
                    foreach (var entry in _pendingCommands.ToList())
                    {
                        int separator = entry.Key.LastIndexOf('/');
                        if (separator <= 0 || separator >= entry.Key.Length - 1) continue;
                        string deviceId = entry.Key.Substring(0, separator);
                        string widgetId = entry.Key.Substring(separator + 1);
                        DeviceModel device;
                        if (_devices.TryGetValue(deviceId, out device))
                        {
                            var widget = device.Widgets.FirstOrDefault(x =>
                                String.Equals(x.Id, widgetId, StringComparison.Ordinal));
                            if (widget != null)
                            {
                                widget.CommandState = "SEND_FAILED";
                                ScheduleCommandStateClear(deviceId, widgetId, entry.Value.Id, CommandFailureVisibleMs);
                            }
                        }
                    }
                    _pendingCommands.Clear();
                    PublishSnapshotLocked();
                }
            }
            if (changed && ConnectionChanged != null) ConnectionChanged(value);
        }

        private void PublishSnapshotLocked(bool forcePersist = false)
        {
            PersistSnapshotLocked(forcePersist);
            var handler = DevicesChanged;
            if (handler == null) return;
            handler(CloneDevices(_devices.Values));
        }

        private void WriteLog(string message) { if (Log != null) Log(message); }

        private void CloseSocket()
        {
            if (_reader != null) { _reader.Dispose(); _reader = null; }
            if (_writer != null) { _writer.Dispose(); _writer = null; }
            if (_socket != null) { _socket.Dispose(); _socket = null; }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true; Stop(); _writeLock.Dispose();
        }
    }
}


namespace ESP32AIControl.UWP
{
    // Persistent equivalent of Android TrainedCommandStore.
    public sealed class TrainedVoiceCommand
    {
        public string Phrase { get; set; }
        public string DeviceId { get; set; }
        public string WidgetId { get; set; }
        public string Value { get; set; }
        public List<string> Variants { get; set; }

        public TrainedVoiceCommand()
        {
            Phrase = ""; DeviceId = ""; WidgetId = ""; Value = "1";
            Variants = new List<string>();
        }
    }

    public sealed class TrainedVoiceCommandStore
    {
        private const string StorageKey = "trained_voice_commands";

        public IList<TrainedVoiceCommand> Load()
        {
            try
            {
                var raw = Windows.Storage.ApplicationData.Current.LocalSettings.Values[StorageKey] as string;
                if (String.IsNullOrWhiteSpace(raw)) return new List<TrainedVoiceCommand>();
                var array = JArray.Parse(raw);
                var result = new List<TrainedVoiceCommand>();
                foreach (var item in array.OfType<JObject>())
                {
                    var phrase = ((string)item["phrase"] ?? "").Trim();
                    if (phrase.Length == 0) continue;
                    var variants = item["variants"] is JArray
                        ? ((JArray)item["variants"]).Values<string>().Where(x => !String.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
                        : new List<string>();
                    if (variants.Count == 0) variants.Add(phrase);
                    result.Add(new TrainedVoiceCommand {
                        Phrase = phrase, DeviceId = (string)item["deviceId"] ?? "",
                        WidgetId = (string)item["widgetId"] ?? "", Value = (string)item["value"] ?? "1",
                        Variants = variants
                    });
                }
                return result;
            }
            catch { return new List<TrainedVoiceCommand>(); }
        }

        public void Save(IEnumerable<TrainedVoiceCommand> commands)
        {
            var array = new JArray();
            foreach (var command in commands ?? Enumerable.Empty<TrainedVoiceCommand>())
                array.Add(new JObject {
                    ["phrase"] = command.Phrase ?? "",
                    ["deviceId"] = command.DeviceId ?? "",
                    ["widgetId"] = command.WidgetId ?? "",
                    ["value"] = command.Value ?? "",
                    ["variants"] = new JArray((command.Variants ?? new List<string>()).Distinct(StringComparer.OrdinalIgnoreCase))
                });
            string serialized = array.ToString(Formatting.None);
            // One LocalSettings value is limited to roughly 8 KB. Refuse an
            // oversized update instead of throwing during UI interaction or
            // replacing the user's existing training set with truncated data.
            if (serialized.Length > 6000)
            {
                MarfaCoreDiagnostics.Log("Trained voice commands were not saved: serialized data exceeds the safe LocalSettings limit; existing commands were preserved.");
                return;
            }
            Windows.Storage.ApplicationData.Current.LocalSettings.Values[StorageKey] = serialized;
        }

        public void Add(TrainedVoiceCommand command)
        {
            var all = Load().Where(x => !(String.Equals(x.Phrase, command.Phrase, StringComparison.OrdinalIgnoreCase)
                && x.DeviceId == command.DeviceId && x.WidgetId == command.WidgetId)).ToList();
            command.Variants = (command.Variants ?? new List<string>()).Concat(new[] { command.Phrase })
                .Where(x => !String.IsNullOrWhiteSpace(x)).Select(x => x.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            all.Add(command);
            Save(all);
        }

        public void Remove(TrainedVoiceCommand command)
        {
            Save(Load().Where(x => !(x.Phrase == command.Phrase && x.DeviceId == command.DeviceId
                && x.WidgetId == command.WidgetId && x.Value == command.Value)));
        }

        public void AddVariant(string phrase, string variant)
        {
            phrase = (phrase ?? "").Trim(); variant = (variant ?? "").Trim();
            if (phrase.Length == 0 || variant.Length == 0) return;
            var all = Load();
            foreach (var command in all.Where(x => String.Equals(x.Phrase, phrase, StringComparison.OrdinalIgnoreCase)))
                if (!command.Variants.Contains(variant, StringComparer.OrdinalIgnoreCase)) command.Variants.Add(variant);
            Save(all);
        }

        public void Clear() { Windows.Storage.ApplicationData.Current.LocalSettings.Values.Remove(StorageKey); }
    }
}


namespace ESP32AIControl.UWP
{

    // Durable queue for user-scheduled device commands. The queue survives app restarts.
    public sealed class DelayedDeviceCommand
    {
        public string Id { get; set; }
        public string DeviceId { get; set; }
        public string DeviceName { get; set; }
        public string WidgetId { get; set; }
        public string WidgetName { get; set; }
        public string Value { get; set; }
        public long ExecuteAtUnixMs { get; set; }
        public long CreatedAtUnixMs { get; set; }
        // All device actions from one spoken multi-action command share this ID.
        // Older queue entries have an empty ID and remain individually cancellable.
        public string CommandGroupId { get; set; }
        // PENDING, DISPATCHING, or NEEDS_REVIEW. Empty is treated as legacy PENDING.
        public string ExecutionState { get; set; }
        // Serialized prerequisite snapshot for compatibility and quick telemetry gating.
        public string ScenarioPrerequisitesJson { get; set; }
        // Original user targets and the approved expanded plan. The scheduler uses
        // these manifests to re-plan against current device/scenario state after restart.
        public string ScenarioRequestedActionsJson { get; set; }
        public string ScenarioPlannedActionsJson { get; set; }
    }

    public sealed class DelayedCommandStore
    {
        private readonly object _gate = new object();
        private const string SettingKey = "delayed_device_commands";
        private const string FileName = "delayed-device-commands.json";
        private List<DelayedDeviceCommand> _items;
        private bool _loadFailed;
        private string _loadError;

        public DelayedCommandStore()
        {
            Load();
        }

        public IList<DelayedDeviceCommand> GetAll()
        {
            lock (_gate)
            {
                EnsureLoadedLocked();
                return _items.OrderBy(x => x.ExecuteAtUnixMs).Select(Clone).ToList();
            }
        }

        public bool Add(DelayedDeviceCommand command)
        {
            if (command == null) throw new ArgumentNullException("command");
            return AddRange(new[] { command });
        }

        // A multi-action voice command is persisted as one transaction so a
        // storage failure cannot leave only part of its actions in the queue.
        public bool AddRange(IEnumerable<DelayedDeviceCommand> commands)
        {
            if (commands == null) throw new ArgumentNullException("commands");
            var additions = commands.Where(x => x != null).Select(Clone).ToList();
            foreach (var item in additions)
                if (String.IsNullOrWhiteSpace(item.ExecutionState)) item.ExecutionState = "PENDING";
            if (additions.Count == 0) return true;
            lock (_gate)
            {
                if (_loadFailed) return false;
                var next = _items.Select(Clone).ToList();
                next.AddRange(additions);
                if (!SaveLocked(next)) return false;
                _items = next;
                return true;
            }
        }

        public bool Remove(string id)
        {
            lock (_gate)
            {
                if (_loadFailed) return false;
                var next = _items.Where(x => !String.Equals(x.Id, id, StringComparison.Ordinal))
                    .Select(Clone).ToList();
                if (next.Count == _items.Count) return false;
                if (!SaveLocked(next)) return false;
                _items = next;
                return true;
            }
        }

        // Remove every still-pending member of one spoken command in a single
        // persisted update. Legacy rows without a group ID fall back to one ID.
        public bool RemoveGroup(string commandGroupId, string fallbackId)
        {
            lock (_gate)
            {
                if (_loadFailed) return false;
                var matching = _items.Where(x =>
                    String.IsNullOrWhiteSpace(commandGroupId)
                        ? String.Equals(x.Id, fallbackId, StringComparison.Ordinal)
                        : String.Equals(x.CommandGroupId, commandGroupId, StringComparison.Ordinal)).ToList();
                if (matching.Count == 0) return false;

                // Cancellation and dispatch claim must be mutually exclusive even
                // if a caller reaches this store from a different thread. The UI
                // also checks its in-flight set, but only the persisted state under
                // this lock can close the gap between that check and TryMarkDispatching.
                if (matching.Any(x =>
                    String.Equals(x.ExecutionState, "DISPATCHING", StringComparison.OrdinalIgnoreCase)))
                {
                    MarfaCoreDiagnostics.Log("MARFA delayed group cancellation refused: dispatch already claimed group=" +
                        (String.IsNullOrWhiteSpace(commandGroupId) ? fallbackId : commandGroupId));
                    return false;
                }

                var next = _items.Where(x =>
                    String.IsNullOrWhiteSpace(commandGroupId)
                        ? !String.Equals(x.Id, fallbackId, StringComparison.Ordinal)
                        : !String.Equals(x.CommandGroupId, commandGroupId, StringComparison.Ordinal))
                    .Select(Clone).ToList();
                if (!SaveLocked(next)) return false;
                _items = next;
                return true;
            }
        }

        // Persist the dispatch claim before publishing MQTT. If the process dies
        // after this point, startup treats the whole command group as uncertain.
        public bool TryMarkDispatching(string id)
        {
            lock (_gate)
            {
                if (_loadFailed) return false;
                var current = _items.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.Ordinal));
                if (current == null) return false;
                if (!String.IsNullOrWhiteSpace(current.ExecutionState) &&
                    !String.Equals(current.ExecutionState, "PENDING", StringComparison.OrdinalIgnoreCase))
                    return false;
                var next = _items.Select(Clone).ToList();
                var item = next.First(x => String.Equals(x.Id, id, StringComparison.Ordinal));
                item.ExecutionState = "DISPATCHING";
                if (!SaveLocked(next)) return false;
                _items = next;
                return true;
            }
        }

        // A member's delivery outcome is uncertain. Block every still-pending
        // member of its composite command so later actions cannot overtake it.
        public bool MarkGroupNeedsReview(string commandGroupId, string fallbackId)
        {
            lock (_gate)
            {
                if (_loadFailed) return false;
                var next = _items.Select(Clone).ToList();
                var affected = next.Where(x =>
                    String.IsNullOrWhiteSpace(commandGroupId)
                        ? String.Equals(x.Id, fallbackId, StringComparison.Ordinal)
                        : String.Equals(x.CommandGroupId, commandGroupId, StringComparison.Ordinal)).ToList();
                if (affected.Count == 0) return false;
                foreach (var item in affected)
                    if (String.IsNullOrWhiteSpace(item.ExecutionState) ||
                        String.Equals(item.ExecutionState, "PENDING", StringComparison.OrdinalIgnoreCase) ||
                        String.Equals(item.ExecutionState, "DISPATCHING", StringComparison.OrdinalIgnoreCase))
                        item.ExecutionState = "NEEDS_REVIEW";
                if (!SaveLocked(next)) return false;
                _items = next;
                return true;
            }
        }

        // Called on app resume as well as startup. Preserve rows whose async
        // dispatch is still alive in this process; quarantine orphaned claims.
        public int RecoverInterruptedDispatches(IEnumerable<string> activeDispatchIds)
        {
            lock (_gate)
            {
                if (_loadFailed) return 0;
                var active = new HashSet<string>(activeDispatchIds ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
                var uncertainGroups = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in _items.Where(x =>
                    String.Equals(x.ExecutionState, "DISPATCHING", StringComparison.OrdinalIgnoreCase) &&
                    !active.Contains(x.Id)))
                    uncertainGroups.Add(String.IsNullOrWhiteSpace(item.CommandGroupId)
                        ? "ID:" + item.Id : "GROUP:" + item.CommandGroupId);
                if (uncertainGroups.Count == 0) return 0;

                var next = _items.Select(Clone).ToList();
                int changed = 0;
                foreach (var item in next)
                {
                    string key = String.IsNullOrWhiteSpace(item.CommandGroupId)
                        ? "ID:" + item.Id : "GROUP:" + item.CommandGroupId;
                    if (uncertainGroups.Contains(key) &&
                        (String.IsNullOrWhiteSpace(item.ExecutionState) ||
                         String.Equals(item.ExecutionState, "PENDING", StringComparison.OrdinalIgnoreCase) ||
                         String.Equals(item.ExecutionState, "DISPATCHING", StringComparison.OrdinalIgnoreCase)))
                    {
                        item.ExecutionState = "NEEDS_REVIEW";
                        changed++;
                    }
                }
                if (!SaveLocked(next))
                {
                    MarfaCoreDiagnostics.Log("MARFA delayed resume recovery could not persist NEEDS_REVIEW; automatic dispatch remains blocked in this session");
                    _items = next;
                    return changed;
                }
                _items = next;
                MarfaCoreDiagnostics.Log("MARFA delayed resume recovery quarantined " + changed + " rows");
                return changed;
            }
        }

        private void Load()
        {
            lock (_gate)
            {
                try
                {
                    string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, FileName);
                    bool migrated = false;
                    string json = File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8) : "";
                    if (String.IsNullOrWhiteSpace(json) && !File.Exists(path))
                    {
                        object raw;
                        json = ApplicationData.Current.LocalSettings.Values.TryGetValue(SettingKey, out raw)
                            ? Convert.ToString(raw) : "";
                        migrated = !String.IsNullOrWhiteSpace(json);
                    }
                    _items = String.IsNullOrWhiteSpace(json)
                        ? new List<DelayedDeviceCommand>()
                        : (JsonConvert.DeserializeObject<List<DelayedDeviceCommand>>(json) ?? new List<DelayedDeviceCommand>());

                    // Move legacy LocalSettings data to a file before deleting the
                    // old copy: LocalSettings values are limited to 8 KB each.
                    if (migrated)
                    {
                        if (SaveLocked(_items))
                            ApplicationData.Current.LocalSettings.Values.Remove(SettingKey);
                        else
                        {
                            _loadFailed = true;
                            _loadError = "Не удалось перенести очередь из LocalSettings в файл.";
                            MarfaCoreDiagnostics.Log("MARFA delayed queue migration failed; legacy copy retained and writes disabled");
                        }
                    }

                    // A persisted DISPATCHING row means the app may have stopped
                    // between MQTT publish and queue removal. Never replay it blindly.
                    var uncertainGroups = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var item in _items.Where(x =>
                        String.Equals(x.ExecutionState, "DISPATCHING", StringComparison.OrdinalIgnoreCase)))
                        uncertainGroups.Add(String.IsNullOrWhiteSpace(item.CommandGroupId)
                            ? "ID:" + item.Id : "GROUP:" + item.CommandGroupId);
                    if (uncertainGroups.Count > 0)
                    {
                        foreach (var item in _items)
                        {
                            string key = String.IsNullOrWhiteSpace(item.CommandGroupId)
                                ? "ID:" + item.Id : "GROUP:" + item.CommandGroupId;
                            if (uncertainGroups.Contains(key) &&
                                (String.IsNullOrWhiteSpace(item.ExecutionState) ||
                                 String.Equals(item.ExecutionState, "PENDING", StringComparison.OrdinalIgnoreCase) ||
                                 String.Equals(item.ExecutionState, "DISPATCHING", StringComparison.OrdinalIgnoreCase)))
                                item.ExecutionState = "NEEDS_REVIEW";
                        }
                        if (!SaveLocked(_items))
                            MarfaCoreDiagnostics.Log("MARFA delayed recovery state could not be persisted; uncertain rows remain blocked in memory");
                        else
                            MarfaCoreDiagnostics.Log("MARFA delayed recovery: interrupted command groups marked NEEDS_REVIEW");
                    }
                }
                catch (Exception ex)
                {
                    _items = new List<DelayedDeviceCommand>();
                    _loadFailed = true;
                    _loadError = ex.Message;
                    MarfaCoreDiagnostics.Log("MARFA delayed command store load failed; writes disabled: " + ex.Message);
                }
            }
        }

        private void EnsureLoadedLocked()
        {
            if (_loadFailed)
                throw new InvalidOperationException("Очередь отложенных команд не прочитана. Запись заблокирована, чтобы не потерять сохранённые команды. " + _loadError);
        }

        private bool SaveLocked(IList<DelayedDeviceCommand> items)
        {
            string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, FileName);
            string tempPath = path + ".tmp";
            try
            {
                // Commit a complete file before replacing the previous queue.
                // This avoids LocalSettings' 8 KB per-value ceiling and keeps the
                // previous durable queue intact if serialization/write fails.
                File.WriteAllText(tempPath, JsonConvert.SerializeObject(items), new UTF8Encoding(false));
                if (File.Exists(path))
                    UwpFileOperations.ReplaceFile(tempPath, path);
                else
                    File.Move(tempPath, path);
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                MarfaCoreDiagnostics.Log("MARFA delayed command store save failed; previous queue retained: " + ex.Message);
                return false;
            }
        }

        private static DelayedDeviceCommand Clone(DelayedDeviceCommand item)
        {
            return new DelayedDeviceCommand {
                Id = item.Id, DeviceId = item.DeviceId, DeviceName = item.DeviceName,
                WidgetId = item.WidgetId, WidgetName = item.WidgetName, Value = item.Value,
                ExecuteAtUnixMs = item.ExecuteAtUnixMs, CreatedAtUnixMs = item.CreatedAtUnixMs,
                CommandGroupId = item.CommandGroupId, ExecutionState = item.ExecutionState,
                ScenarioPrerequisitesJson = item.ScenarioPrerequisitesJson,
                ScenarioRequestedActionsJson = item.ScenarioRequestedActionsJson,
                ScenarioPlannedActionsJson = item.ScenarioPlannedActionsJson
            };
        }
    }

    public sealed class AutomationCondition
    {
        public string WidgetId { get; set; }
        public string Operator { get; set; }
        public double Threshold { get; set; }
        public string Connector { get; set; }
        public AutomationCondition() { WidgetId = ""; Operator = ">"; Connector = "AND"; }
    }

    public sealed class AutomationAction
    {
        public string DeviceId { get; set; }
        public string WidgetId { get; set; }
        public string Value { get; set; }
        public AutomationAction() { DeviceId = ""; WidgetId = ""; Value = "1"; }
    }

    public sealed class AutomationScenario
    {
        public string Id { get; set; }
        public string Title { get; set; }
        public string Message { get; set; }
        public bool Enabled { get; set; }
        public bool NotificationEnabled { get; set; }
        public string ActionType { get; set; }
        public List<AutomationCondition> Conditions { get; set; }
        public List<AutomationAction> Actions { get; set; }
        // Legacy single-condition/single-action fields retained for migration
        // from automation_scenarios_v1 and Android-compatible JSON.
        public string DeviceId { get; set; }
        public string WidgetId { get; set; }
        public string Operator { get; set; }
        public double Threshold { get; set; }
        public string ActionDeviceId { get; set; }
        public string ActionWidgetId { get; set; }
        public string ActionValue { get; set; }
        [JsonIgnore]
        public string TriggerWidgetId { get; set; }
        [JsonIgnore]
        public string TriggerValue { get; set; }
        // Android Scenario.verify* parity. Widget identity is
        // retained for compatibility and diagnostics, as in the Android model.
        public bool VerifyEnabled { get; set; }
        public int VerifyTimeoutSec { get; set; }
        public string VerifyDeviceId { get; set; }
        public string VerifyWidgetId { get; set; }
        public string VerifyOperator { get; set; }
        public double VerifyValue { get; set; }
        public string VerifySuccessMessage { get; set; }
        public string VerifyFailureMessage { get; set; }
        public AutomationScenario()
        {
            Id = Guid.NewGuid().ToString("N"); Title = "Новый сценарий";
            Message = "Условие выполнено: {value}"; Enabled = true;
            NotificationEnabled = true; ActionType = "NOTIFICATION";
            Conditions = new List<AutomationCondition>();
            Actions = new List<AutomationAction>();
            DeviceId = ""; WidgetId = ""; Operator = ">"; Threshold = 0.0;
            ActionDeviceId = ""; ActionWidgetId = ""; ActionValue = "1";
            TriggerWidgetId = ""; TriggerValue = "";
            VerifyEnabled = false; VerifyTimeoutSec = 30;
            VerifyDeviceId = ""; VerifyWidgetId = ""; VerifyOperator = "=";
            VerifyValue = 1.0;
            VerifySuccessMessage = "Подтверждение получено: {value}";
            VerifyFailureMessage = "Подтверждение не получено";
        }
    }

    // Persists scenario definitions and evaluates edge-triggered conditions against live MQTT snapshots.
    public sealed class ScenarioAutomationStore
    {
        private const string SettingKey = "automation_scenarios_v1";
        private const string DefinitionsFileName = "automation-scenarios.json";
        private const string DefinitionsBackupFileName = "automation-scenarios.json.bak";
        private const string RuntimeKey = "automation_scenario_edges_v1";
        private const string RuntimeChecksumKey = RuntimeKey + "_checksum";
        private readonly object _gate = new object();
        private List<AutomationScenario> _items;
        private Dictionary<string, bool> _edges;
        private Dictionary<string, long> _durationStartedAt;
        private HashSet<string> _durationFired;
        private Dictionary<string, long> _widgetOnSinceAt;
        // Android-compatible per-condition state and live-update latch.
        private Dictionary<string, Dictionary<int, bool>> _conditionValues;
        private HashSet<string> _awaitingTrueUpdates;
        private Dictionary<string, long> _widgetLastUpdatedAt;
        // If persisted edge state is incomplete/corrupt, prime current telemetry
        // without firing actions. This prevents a restart from replaying true edges.
        private bool _runtimeStateNeedsBaseline;
        private bool _definitionsLoadFailed;
        private bool _definitionsPrimaryInvalid;

        public ScenarioAutomationStore() { Load(); }

        public IList<AutomationScenario> GetAll()
        {
            lock (_gate) return _items.Select(Clone).ToList();
        }

        public bool Save(AutomationScenario scenario)
        {
            if (scenario == null) throw new ArgumentNullException("scenario");
            lock (_gate)
            {
                if (_definitionsLoadFailed) return false;
                var next = _items.Select(Clone).ToList();
                int index = next.FindIndex(x => x.Id == scenario.Id);
                if (index < 0) next.Add(Clone(scenario)); else next[index] = Clone(scenario);
                if (!PersistDefinitionsLocked(next)) return false;

                _items = next;
                _edges.Remove(scenario.Id);
                _durationStartedAt.Remove(scenario.Id);
                _durationFired.Remove(scenario.Id);
                _conditionValues.Remove(scenario.Id);
                _awaitingTrueUpdates.Remove(scenario.Id);
                if (!PersistEdgesLocked()) _runtimeStateNeedsBaseline = true;
                return true;
            }
        }

        // Match Android ScenarioEngine.primeFromStoredValues() after a newly
        // created Marfa rule: the current sensor snapshot is a baseline, not a
        // fresh FALSE->TRUE edge that should execute the rule immediately.
        public void PrimeScenarioFromDevices(string scenarioId, IEnumerable<DeviceModel> devices)
        {
            if (String.IsNullOrWhiteSpace(scenarioId)) return;
            var values = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var device in devices ?? Enumerable.Empty<DeviceModel>())
            {
                foreach (var widget in device.Widgets ?? new ObservableCollection<WidgetModel>())
                {
                    if (widget == null || String.IsNullOrWhiteSpace(widget.Id)) continue;
                    double number;
                    if (Double.TryParse((widget.Value ?? "").Replace(',', '.'), NumberStyles.Any,
                        CultureInfo.InvariantCulture, out number))
                        values[widget.Id] = number;
                }
            }

            lock (_gate)
            {
                var scenario = _items.FirstOrDefault(x =>
                    String.Equals(x.Id, scenarioId, StringComparison.Ordinal));
                if (scenario == null) return;
                _edges[scenarioId] = EvaluateConditions(scenario.Conditions, values) == true;
                var conditionStates = new Dictionary<int, bool>();
                for (int i = 0; i < scenario.Conditions.Count; i++)
                {
                    double current;
                    if (!String.Equals(scenario.Conditions[i].Operator, "ON_FOR_GT", StringComparison.OrdinalIgnoreCase) &&
                        values.TryGetValue(scenario.Conditions[i].WidgetId, out current))
                        conditionStates[i] = Compare(current, scenario.Conditions[i]);
                }
                _conditionValues[scenarioId] = conditionStates;
                _awaitingTrueUpdates.Remove(scenarioId);
                foreach (var device in devices ?? Enumerable.Empty<DeviceModel>())
                    foreach (var widget in device.Widgets ?? new ObservableCollection<WidgetModel>())
                        if (widget != null && !String.IsNullOrWhiteSpace(widget.Id) && widget.LastUpdatedUnixMs > 0)
                            _widgetLastUpdatedAt[widget.Id] = widget.LastUpdatedUnixMs;
                _durationStartedAt.Remove(scenarioId);
                _durationFired.Remove(scenarioId);
                if (!PersistEdgesLocked()) _runtimeStateNeedsBaseline = true;
            }
        }

        public bool Delete(string id)
        {
            lock (_gate)
            {
                if (_definitionsLoadFailed) return false;
                var next = _items.Select(Clone).ToList();
                if (next.RemoveAll(x => String.Equals(x.Id, id, StringComparison.Ordinal)) == 0)
                    return false;
                if (!PersistDefinitionsLocked(next)) return false;

                _items = next;
                _edges.Remove(id);
                _durationStartedAt.Remove(id);
                _durationFired.Remove(id);
                _conditionValues.Remove(id);
                _awaitingTrueUpdates.Remove(id);
                if (!PersistEdgesLocked()) _runtimeStateNeedsBaseline = true;
                return true;
            }
        }

        public bool SetEnabled(string id, bool enabled)
        {
            lock (_gate)
            {
                if (_definitionsLoadFailed) return false;
                var next = _items.Select(Clone).ToList();
                var item = next.FirstOrDefault(x => String.Equals(x.Id, id, StringComparison.Ordinal));
                if (item == null) return false;
                if (item.Enabled == enabled) return true;
                item.Enabled = enabled;
                if (!PersistDefinitionsLocked(next)) return false;

                _items = next;
                _edges.Remove(id);
                _durationStartedAt.Remove(id);
                _durationFired.Remove(id);
                // Android ScenarioEngine.cancelScenario() clears the per-condition
                // edge cache and the "wait for next TRUE update" latch on every
                // enable/disable transition. Retaining either here can suppress a
                // legitimate new edge or leave a scenario permanently disarmed.
                _conditionValues.Remove(id);
                _awaitingTrueUpdates.Remove(id);
                if (!PersistEdgesLocked()) _runtimeStateNeedsBaseline = true;
                return true;
            }
        }

        public IList<AutomationScenario> Evaluate(IEnumerable<DeviceModel> devices, bool mqttAvailable = true)
        {
            var values = new Dictionary<string, double>(StringComparer.Ordinal);
            var rawValues = new Dictionary<string, string>(StringComparer.Ordinal);
            var widgetTimestamps = new Dictionary<string, long>(StringComparer.Ordinal);
            var deviceList = (devices ?? Enumerable.Empty<DeviceModel>()).ToList();
            var widgetCounts = deviceList.SelectMany(d => d.Widgets ?? new ObservableCollection<WidgetModel>())
                .Where(w => w != null && !String.IsNullOrWhiteSpace(w.Id))
                .GroupBy(w => w.Id, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
            foreach (var device in deviceList)
            {
                foreach (var widget in device.Widgets ?? new ObservableCollection<WidgetModel>())
                {
                    if (widget == null || String.IsNullOrWhiteSpace(widget.Id)) continue;
                    if (widgetCounts[widget.Id] != 1)
                    {
                        MarfaCoreDiagnostics.Log("Automation skipped duplicate widget ID: " + widget.Id);
                        continue;
                    }
                    rawValues[widget.Id] = widget.Value ?? "";
                    widgetTimestamps[widget.Id] = widget.LastUpdatedUnixMs;
                    double number;
                    if (Double.TryParse((widget.Value ?? "").Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out number))
                        values[widget.Id] = number;
                }
            }

            var triggered = new List<AutomationScenario>();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            bool stateChanged = false;
            lock (_gate)
            {
                if (_runtimeStateNeedsBaseline)
                {
                    bool completeSnapshot = _items.Where(x => x.Enabled)
                        .SelectMany(x => x.Conditions ?? new List<AutomationCondition>())
                        .All(condition => rawValues.ContainsKey(condition.WidgetId));
                    if (!completeSnapshot) return triggered;
                    PrimeRuntimeStateLocked(rawValues, values, now);
                    foreach (var pair in widgetTimestamps)
                        if (pair.Value > 0) _widgetLastUpdatedAt[pair.Key] = pair.Value;
                    if (PersistEdgesLocked()) _runtimeStateNeedsBaseline = false;
                    MarfaCoreDiagnostics.Log("Automation runtime state was incomplete; current telemetry primed without firing scenarios.");
                    return triggered;
                }

                // DevicesChanged also fires for local command-state snapshots. A widget
                // is considered updated only when its MQTT value timestamp advances.
                var updatedWidgetIds = new HashSet<string>(StringComparer.Ordinal);
                foreach (var pair in widgetTimestamps)
                {
                    long previous;
                    if (!_widgetLastUpdatedAt.TryGetValue(pair.Key, out previous))
                    {
                        if (pair.Value > 0)
                        {
                            _widgetLastUpdatedAt[pair.Key] = pair.Value;
                            // Android ScenarioEngine receives the first real
                            // MQTT value as an event; only explicit runtime
                            // baseline priming suppresses it.
                            updatedWidgetIds.Add(pair.Key);
                        }
                        stateChanged = true;
                    }
                    else if (pair.Value > previous)
                    {
                        updatedWidgetIds.Add(pair.Key);
                        _widgetLastUpdatedAt[pair.Key] = pair.Value;
                        stateChanged = true;
                    }
                }

                foreach (var pair in rawValues)
                {
                    double binaryValue;
                    if (!Double.TryParse((pair.Value ?? "").Trim().Replace(',', '.'),
                        NumberStyles.Any, CultureInfo.InvariantCulture, out binaryValue))
                        continue;
                    // Android records widgetOnSinceAt only for the binary 0/1
                    // convention. A positive analogue value (e.g. 24°C) must
                    // not become the start time of a later duration rule.
                    if (binaryValue == 1.0)
                    {
                        if (!_widgetOnSinceAt.ContainsKey(pair.Key))
                        {
                            _widgetOnSinceAt[pair.Key] = now;
                            stateChanged = true;
                        }
                    }
                    else if (binaryValue == 0.0 &&
                        _widgetOnSinceAt.Remove(pair.Key)) stateChanged = true;
                }

                foreach (var scenario in _items.Where(x => x.Enabled))
                {
                    if (scenario.Conditions != null && scenario.Conditions.Count == 1 &&
                        String.Equals(scenario.Conditions[0].Operator, "ON_FOR_GT", StringComparison.OrdinalIgnoreCase))
                    {
                        var condition = scenario.Conditions[0];
                        string raw;
                        if (!rawValues.TryGetValue(condition.WidgetId, out raw)) continue;
                        if (!IsOnValue(raw))
                        {
                            if (_durationStartedAt.Remove(scenario.Id)) stateChanged = true;
                            if (_durationFired.Remove(scenario.Id)) stateChanged = true;
                            continue;
                        }
                        long started;
                        if (!_widgetOnSinceAt.TryGetValue(condition.WidgetId, out started))
                        {
                            started = now;
                            _widgetOnSinceAt[condition.WidgetId] = started;
                            stateChanged = true;
                        }
                        long previousStarted;
                        if (!_durationStartedAt.TryGetValue(scenario.Id, out previousStarted) || previousStarted != started)
                        {
                            _durationStartedAt[scenario.Id] = started;
                            stateChanged = true;
                        }
                        long durationMs = (long)Math.Max(1.0, condition.Threshold * 60000.0);
                        // Android triggers the scenario independently of MQTT
                        // availability; action dispatch reports publish failure later.
                        if (!_durationFired.Contains(scenario.Id) && now - started >= durationMs)
                        {
                            var durationTrigger = Clone(scenario);
                            durationTrigger.TriggerWidgetId = condition.WidgetId;
                            durationTrigger.TriggerValue = raw;
                            triggered.Add(durationTrigger);
                            if (_durationFired.Add(scenario.Id)) stateChanged = true;
                        }
                        continue;
                    }

                    var conditions = scenario.Conditions ?? new List<AutomationCondition>();
                    if (!conditions.Any(condition => updatedWidgetIds.Contains(condition.WidgetId)))
                        continue;

                    Dictionary<int, bool> previousConditionValues;
                    if (!_conditionValues.TryGetValue(scenario.Id, out previousConditionValues))
                    {
                        previousConditionValues = new Dictionary<int, bool>();
                        _conditionValues[scenario.Id] = previousConditionValues;
                    }
                    bool fallingEdge = false;
                    for (int i = 0; i < conditions.Count; i++)
                    {
                        var condition = conditions[i];
                        if (String.Equals(condition.Operator, "ON_FOR_GT", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!updatedWidgetIds.Contains(condition.WidgetId)) continue;
                        double currentValue;
                        if (!values.TryGetValue(condition.WidgetId, out currentValue)) continue;
                        bool currentMatch = Compare(currentValue, condition);
                        bool previousMatch;
                        if (previousConditionValues.TryGetValue(i, out previousMatch) &&
                            previousMatch && !currentMatch)
                            fallingEdge = true;
                        previousConditionValues[i] = currentMatch;
                        stateChanged = true;
                    }

                    if (fallingEdge)
                    {
                        _edges[scenario.Id] = false;
                        _awaitingTrueUpdates.Add(scenario.Id);
                        stateChanged = true;
                        continue;
                    }

                    bool? match = EvaluateConditions(conditions, values);
                    if (!match.HasValue) continue;
                    if (!match.Value)
                    {
                        bool wasTrue;
                        if (!_edges.TryGetValue(scenario.Id, out wasTrue) || wasTrue)
                        {
                            _edges[scenario.Id] = false;
                            stateChanged = true;
                        }
                        continue;
                    }


                    if (_awaitingTrueUpdates.Contains(scenario.Id))
                    {
                        bool updatedConditionTrue = false;
                        for (int i = 0; i < conditions.Count; i++)
                        {
                            if (!updatedWidgetIds.Contains(conditions[i].WidgetId)) continue;
                            double currentValue;
                            if (values.TryGetValue(conditions[i].WidgetId, out currentValue) &&
                                Compare(currentValue, conditions[i]))
                            {
                                updatedConditionTrue = true;
                                break;
                            }
                        }
                        if (!updatedConditionTrue) continue;
                        _awaitingTrueUpdates.Remove(scenario.Id);
                        stateChanged = true;
                    }

                    bool edgeWasTrue;
                    bool hadEdge = _edges.TryGetValue(scenario.Id, out edgeWasTrue);
                    if (!hadEdge || !edgeWasTrue)
                    {
                        var triggerWidgetId = conditions.First(condition => updatedWidgetIds.Contains(condition.WidgetId)).WidgetId;
                        var triggeredScenario = Clone(scenario);
                        triggeredScenario.TriggerWidgetId = triggerWidgetId;
                        triggeredScenario.TriggerValue = rawValues.ContainsKey(triggerWidgetId) ? rawValues[triggerWidgetId] : "";
                        triggered.Add(triggeredScenario);
                    }
                    if (!hadEdge || !edgeWasTrue)
                    {
                        _edges[scenario.Id] = true;
                        stateChanged = true;
                    }
                }
                if (stateChanged) PersistEdgesLocked();
            }
            return triggered;
        }

        private void PrimeRuntimeStateLocked(IDictionary<string, string> rawValues, IDictionary<string, double> values, long now)
        {
            _edges.Clear();
            _durationStartedAt.Clear();
            _durationFired.Clear();
            _widgetOnSinceAt.Clear();
            _conditionValues.Clear();
            _awaitingTrueUpdates.Clear();
            _widgetLastUpdatedAt.Clear();
            foreach (var pair in rawValues)
                if (IsBinaryOnValue(pair.Value)) _widgetOnSinceAt[pair.Key] = now;

            foreach (var scenario in _items.Where(x => x.Enabled))
            {
                if (scenario.Conditions != null && scenario.Conditions.Count == 1 &&
                    String.Equals(scenario.Conditions[0].Operator, "ON_FOR_GT", StringComparison.OrdinalIgnoreCase))
                {
                    string raw;
                    if (rawValues.TryGetValue(scenario.Conditions[0].WidgetId, out raw) && IsOnValue(raw))
                    {
                        // The previous fired marker is unavailable. Suppress this
                        // already-ON condition until telemetry first returns OFF.
                        _durationStartedAt[scenario.Id] = now;
                        _durationFired.Add(scenario.Id);
                    }
                    continue;
                }
                bool? current = EvaluateConditions(scenario.Conditions, values);
                if (current.HasValue) _edges[scenario.Id] = current.Value;
                var conditionStates = new Dictionary<int, bool>();
                for (int i = 0; i < scenario.Conditions.Count; i++)
                {
                    double value;
                    if (!String.Equals(scenario.Conditions[i].Operator, "ON_FOR_GT", StringComparison.OrdinalIgnoreCase) &&
                        values.TryGetValue(scenario.Conditions[i].WidgetId, out value))
                        conditionStates[i] = Compare(value, scenario.Conditions[i]);
                }
                _conditionValues[scenario.Id] = conditionStates;
            }
        }

        private static bool? EvaluateConditions(IList<AutomationCondition> conditions, IDictionary<string, double> values)
        {
            if (conditions == null || conditions.Count == 0) return false;
            // Android conditionMatches() returns UNKNOWN for ON_FOR_GT; it is
            // supported only as a single-condition duration rule.
            if (conditions.Any(condition =>
                String.Equals(condition.Operator, "ON_FOR_GT", StringComparison.OrdinalIgnoreCase)))
                return null;
            double first;
            if (!values.TryGetValue(conditions[0].WidgetId, out first)) return null;
            bool result = Compare(first, conditions[0]);
            for (int i = 1; i < conditions.Count; i++)
            {
                double current;
                if (!values.TryGetValue(conditions[i].WidgetId, out current)) return null;
                bool next = Compare(current, conditions[i]);
                result = String.Equals(conditions[i].Connector, "OR", StringComparison.OrdinalIgnoreCase)
                    ? result || next : result && next;
            }
            return result;
        }

        private static bool Compare(double value, AutomationCondition condition)
        {
            switch (condition.Operator)
            {
                case ">": return value > condition.Threshold;
                case ">=": return value >= condition.Threshold;
                case "<": return value < condition.Threshold;
                case "<=": return value <= condition.Threshold;
                case "=": return Math.Abs(value - condition.Threshold) < 0.000001;
                default: return false;
            }
        }

        private void Load()
        {
            lock (_gate)
            {
                LoadDefinitionsLocked();
                var settings = ApplicationData.Current.LocalSettings.Values;
                string[] runtimeKeys = {
                    RuntimeKey, RuntimeKey + "_duration_started",
                    RuntimeKey + "_duration_fired", RuntimeKey + "_widget_on_since",
                    RuntimeKey + "_condition_values", RuntimeKey + "_awaiting_true",
                    RuntimeKey + "_widget_last_updated"
                };
                int presentRuntimeKeys = runtimeKeys.Count(key => settings.ContainsKey(key));
                object checksumRaw;
                string storedChecksum = settings.TryGetValue(RuntimeChecksumKey, out checksumRaw)
                    ? Convert.ToString(checksumRaw) : "";
                bool anyRuntimeState = presentRuntimeKeys > 0 || settings.ContainsKey(RuntimeChecksumKey);
                if (anyRuntimeState)
                {
                    string[] storedValues = runtimeKeys.Select(key =>
                    {
                        object value;
                        return settings.TryGetValue(key, out value) ? Convert.ToString(value) ?? "" : "";
                    }).ToArray();
                    string actualChecksum = ComputeRuntimeChecksum(storedValues);
                    if (presentRuntimeKeys != runtimeKeys.Length ||
                        !String.Equals(storedChecksum, actualChecksum, StringComparison.OrdinalIgnoreCase))
                        _runtimeStateNeedsBaseline = true;
                }
                try
                {
                    object raw;
                    bool exists = settings.TryGetValue(RuntimeKey, out raw);
                    string json = exists ? Convert.ToString(raw) : "";
                    if (exists && String.IsNullOrWhiteSpace(json)) _runtimeStateNeedsBaseline = true;
                    _edges = String.IsNullOrWhiteSpace(json) ? new Dictionary<string, bool>() :
                        DeserializeRuntimeState(json, new Dictionary<string, bool>(), RuntimeKey);
                }
                catch { _edges = new Dictionary<string, bool>(); _runtimeStateNeedsBaseline = true; }
                try
                {
                    object raw;
                    bool exists = settings.TryGetValue(RuntimeKey + "_duration_started", out raw);
                    string json = exists ? Convert.ToString(raw) : "";
                    if (exists && String.IsNullOrWhiteSpace(json)) _runtimeStateNeedsBaseline = true;
                    _durationStartedAt = String.IsNullOrWhiteSpace(json) ? new Dictionary<string, long>() :
                        DeserializeRuntimeState(json, new Dictionary<string, long>(), RuntimeKey + "_duration_started");
                }
                catch { _durationStartedAt = new Dictionary<string, long>(); _runtimeStateNeedsBaseline = true; }
                try
                {
                    object raw;
                    bool exists = settings.TryGetValue(RuntimeKey + "_duration_fired", out raw);
                    string json = exists ? Convert.ToString(raw) : "";
                    if (exists && String.IsNullOrWhiteSpace(json)) _runtimeStateNeedsBaseline = true;
                    _durationFired = String.IsNullOrWhiteSpace(json) ? new HashSet<string>() :
                        DeserializeRuntimeState(json, new HashSet<string>(), RuntimeKey + "_duration_fired");
                }
                catch { _durationFired = new HashSet<string>(); _runtimeStateNeedsBaseline = true; }
                try
                {
                    object raw;
                    bool exists = settings.TryGetValue(RuntimeKey + "_widget_on_since", out raw);
                    string json = exists ? Convert.ToString(raw) : "";
                    if (exists && String.IsNullOrWhiteSpace(json)) _runtimeStateNeedsBaseline = true;
                    _widgetOnSinceAt = String.IsNullOrWhiteSpace(json) ? new Dictionary<string, long>() :
                        DeserializeRuntimeState(json, new Dictionary<string, long>(), RuntimeKey + "_widget_on_since");
                }
                catch { _widgetOnSinceAt = new Dictionary<string, long>(); _runtimeStateNeedsBaseline = true; }
                try
                {
                    object raw;
                    bool exists = settings.TryGetValue(RuntimeKey + "_condition_values", out raw);
                    string json = exists ? Convert.ToString(raw) : "";
                    if (exists && String.IsNullOrWhiteSpace(json)) _runtimeStateNeedsBaseline = true;
                    _conditionValues = String.IsNullOrWhiteSpace(json)
                        ? new Dictionary<string, Dictionary<int, bool>>()
                        : DeserializeRuntimeState(json, new Dictionary<string, Dictionary<int, bool>>(), RuntimeKey + "_condition_values");
                }
                catch { _conditionValues = new Dictionary<string, Dictionary<int, bool>>(); _runtimeStateNeedsBaseline = true; }
                try
                {
                    object raw;
                    bool exists = settings.TryGetValue(RuntimeKey + "_awaiting_true", out raw);
                    string json = exists ? Convert.ToString(raw) : "";
                    if (exists && String.IsNullOrWhiteSpace(json)) _runtimeStateNeedsBaseline = true;
                    _awaitingTrueUpdates = String.IsNullOrWhiteSpace(json) ? new HashSet<string>()
                        : DeserializeRuntimeState(json, new HashSet<string>(), RuntimeKey + "_awaiting_true");
                }
                catch { _awaitingTrueUpdates = new HashSet<string>(); _runtimeStateNeedsBaseline = true; }
                try
                {
                    object raw;
                    bool exists = settings.TryGetValue(RuntimeKey + "_widget_last_updated", out raw);
                    string json = exists ? Convert.ToString(raw) : "";
                    if (exists && String.IsNullOrWhiteSpace(json)) _runtimeStateNeedsBaseline = true;
                    _widgetLastUpdatedAt = String.IsNullOrWhiteSpace(json) ? new Dictionary<string, long>()
                        : DeserializeRuntimeState(json, new Dictionary<string, long>(), RuntimeKey + "_widget_last_updated");
                }
                catch { _widgetLastUpdatedAt = new Dictionary<string, long>(); _runtimeStateNeedsBaseline = true; }
            }
        }

        private void LoadDefinitionsLocked()
        {
            string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, DefinitionsFileName);
            string backupPath = Path.Combine(ApplicationData.Current.LocalFolder.Path, DefinitionsBackupFileName);
            bool primaryExists = File.Exists(path);

            if (primaryExists)
            {
                try
                {
                    _items = ParseDefinitions(File.ReadAllText(path, Encoding.UTF8), "primary");
                    _definitionsLoadFailed = false;
                    return;
                }
                catch (Exception ex)
                {
                    _definitionsPrimaryInvalid = true;
                    MarfaCoreDiagnostics.Log("Automation definitions primary is invalid; trying backup: " + ex.Message);
                }
            }

            if (File.Exists(backupPath))
            {
                try
                {
                    var recovered = ParseDefinitions(File.ReadAllText(backupPath, Encoding.UTF8), "backup");
                    if (!RestoreDefinitionsBackup(path, backupPath))
                    {
                        _items = recovered;
                        _definitionsLoadFailed = true;
                        MarfaCoreDiagnostics.Log("Automation definitions backup loaded but primary restore failed; writes disabled.");
                        return;
                    }
                    _items = recovered;
                    _definitionsPrimaryInvalid = false;
                    _definitionsLoadFailed = false;
                    MarfaCoreDiagnostics.Log("Automation definitions restored from backup: " + _items.Count);
                    return;
                }
                catch (Exception ex)
                {
                    MarfaCoreDiagnostics.Log("Automation definitions backup is invalid: " + ex.Message);
                }
            }

            bool legacyDataPresent = false;
            try
            {
                object raw;
                string legacy = ApplicationData.Current.LocalSettings.Values.TryGetValue(SettingKey, out raw)
                    ? Convert.ToString(raw) : "";
                legacyDataPresent = !String.IsNullOrWhiteSpace(legacy);
                if (legacyDataPresent)
                {
                    var migrated = ParseDefinitions(legacy, "legacy");
                    if (!PersistDefinitionsLocked(migrated))
                    {
                        _items = migrated;
                        _definitionsLoadFailed = true;
                        MarfaCoreDiagnostics.Log("Automation definitions migration deferred; legacy settings retained and writes disabled.");
                        return;
                    }
                    ApplicationData.Current.LocalSettings.Values.Remove(SettingKey);
                    _items = migrated;
                    _definitionsLoadFailed = false;
                    return;
                }
            }
            catch (Exception ex)
            {
                MarfaCoreDiagnostics.Log("Automation definitions legacy data invalid: " + ex.Message);
            }

            if (primaryExists || File.Exists(backupPath) || legacyDataPresent)
            {
                _items = new List<AutomationScenario>();
                _definitionsLoadFailed = true;
                MarfaCoreDiagnostics.Log("Automation definitions primary and backup unreadable; writes disabled.");
                return;
            }
            _items = new List<AutomationScenario>();
            _definitionsLoadFailed = false;
        }

        private static List<AutomationScenario> ParseDefinitions(string json, string source)
        {
            if (String.IsNullOrWhiteSpace(json))
                throw new InvalidDataException("Automation scenario JSON is empty.");
            var loaded = JsonConvert.DeserializeObject<List<AutomationScenario>>(json);
            if (loaded == null)
                throw new InvalidDataException("Automation scenario JSON root is null.");

            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in loaded)
            {
                if (item == null || String.IsNullOrWhiteSpace(item.Id))
                    throw new InvalidDataException("Automation scenario has no valid ID.");
                if (!ids.Add(item.Id))
                    throw new InvalidDataException("Duplicate automation scenario ID: " + item.Id);
                if (String.IsNullOrWhiteSpace(item.Title))
                    item.Title = "Сценарий";
                if (String.IsNullOrWhiteSpace(item.Message))
                    item.Message = "Условие выполнено: {value}";
                if (item.Conditions == null) item.Conditions = new List<AutomationCondition>();
                else item.Conditions = item.Conditions.Where(x =>
                    x != null && !String.IsNullOrWhiteSpace(x.WidgetId) &&
                    !Double.IsNaN(x.Threshold) && !Double.IsInfinity(x.Threshold)).ToList();
                if (item.Conditions.Count == 0 &&
                    !String.IsNullOrWhiteSpace(item.DeviceId) &&
                    !String.IsNullOrWhiteSpace(item.WidgetId) &&
                    !Double.IsNaN(item.Threshold) && !Double.IsInfinity(item.Threshold))
                {
                    item.Conditions.Add(new AutomationCondition {
                        WidgetId = item.WidgetId, Operator = String.IsNullOrWhiteSpace(item.Operator) ? ">" : item.Operator,
                        Threshold = item.Threshold, Connector = "AND"
                    });
                }
                if (item.Conditions.Count == 0)
                    throw new InvalidDataException("Automation scenario has invalid conditions: " + item.Id);
                if (item.Actions == null) item.Actions = new List<AutomationAction>();
                else item.Actions = item.Actions.Where(x => x != null &&
                    !String.IsNullOrWhiteSpace(x.DeviceId) && !String.IsNullOrWhiteSpace(x.WidgetId)).ToList();
                foreach (var action in item.Actions)
                    if (String.IsNullOrWhiteSpace(action.Value)) action.Value = "1";
                if (item.Actions.Count == 0 &&
                    String.Equals(item.ActionType, "MQTT_CONTROL", StringComparison.OrdinalIgnoreCase) &&
                    !String.IsNullOrWhiteSpace(item.ActionDeviceId) &&
                    !String.IsNullOrWhiteSpace(item.ActionWidgetId))
                    item.Actions.Add(new AutomationAction {
                        DeviceId = item.ActionDeviceId, WidgetId = item.ActionWidgetId,
                        Value = String.IsNullOrWhiteSpace(item.ActionValue) ? "1" : item.ActionValue
                    });
                if (String.IsNullOrWhiteSpace(item.DeviceId)) item.DeviceId = "";
                if (String.IsNullOrWhiteSpace(item.WidgetId)) item.WidgetId = item.Conditions[0].WidgetId;
                if (String.IsNullOrWhiteSpace(item.Operator)) item.Operator = item.Conditions[0].Operator;
                if (item.Threshold == 0.0) item.Threshold = item.Conditions[0].Threshold;
                if (item.Actions.Count > 0)
                {
                    if (String.IsNullOrWhiteSpace(item.ActionDeviceId)) item.ActionDeviceId = item.Actions[0].DeviceId;
                    if (String.IsNullOrWhiteSpace(item.ActionWidgetId)) item.ActionWidgetId = item.Actions[0].WidgetId;
                    if (String.IsNullOrWhiteSpace(item.ActionValue)) item.ActionValue = item.Actions[0].Value;
                }
                item.VerifyTimeoutSec = Math.Max(1, Math.Min(300, item.VerifyTimeoutSec));
                if (String.IsNullOrWhiteSpace(item.VerifyOperator)) item.VerifyOperator = "=";
                if (item.VerifyOperator != ">" && item.VerifyOperator != ">=" &&
                    item.VerifyOperator != "<" && item.VerifyOperator != "<=" && item.VerifyOperator != "=")
                    item.VerifyOperator = ">";
                if (Double.IsNaN(item.VerifyValue) || Double.IsInfinity(item.VerifyValue))
                    item.VerifyValue = 1.0;
                if (item.VerifyDeviceId == null) item.VerifyDeviceId = "";
                if (item.VerifyWidgetId == null) item.VerifyWidgetId = "";
                if (item.VerifySuccessMessage == null) item.VerifySuccessMessage = "Подтверждение получено: {value}";
                if (item.VerifyFailureMessage == null) item.VerifyFailureMessage = "Подтверждение не получено";
                // Android keeps incomplete verify settings loadable; startVerification()
                // simply skips them until the user configures a target widget.
                foreach (var condition in item.Conditions)
                {
                    if (condition.Operator != ">" && condition.Operator != ">=" &&
                        condition.Operator != "<" && condition.Operator != "<=" &&
                        condition.Operator != "=" && condition.Operator != "ON_FOR_GT")
                        condition.Operator = ">";
                    condition.Connector = String.Equals(condition.Connector, "OR", StringComparison.OrdinalIgnoreCase)
                        ? "OR" : "AND";
                }
                if (!String.Equals(item.ActionType, "MQTT_CONTROL", StringComparison.OrdinalIgnoreCase))
                    item.ActionType = "NOTIFICATION";
                // Android keeps an empty MQTT action list loadable; execution
                // records NO ACTIONS while the scenario notification still runs.
            }
            return loaded;
        }

        private static bool RestoreDefinitionsBackup(string path, string backupPath)
        {
            string tempPath = path + ".restore.tmp";
            try
            {
                File.Copy(backupPath, tempPath, true);
                if (File.Exists(path)) UwpFileOperations.ReplaceFile(tempPath, path);
                else File.Move(tempPath, path);
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                MarfaCoreDiagnostics.Log("Automation definitions backup restore failed: " + ex.Message);
                return false;
            }
        }

        private bool PersistDefinitionsLocked(IList<AutomationScenario> value)
        {
            string path = Path.Combine(ApplicationData.Current.LocalFolder.Path, DefinitionsFileName);
            string backupPath = Path.Combine(ApplicationData.Current.LocalFolder.Path, DefinitionsBackupFileName);
            string tempPath = path + ".tmp";
            try
            {
                string json = JsonConvert.SerializeObject(value);
                ParseDefinitions(json, "candidate");
                File.WriteAllText(tempPath, json, new UTF8Encoding(false));
                if (File.Exists(path))
                {
                    if (!_definitionsPrimaryInvalid) File.Copy(path, backupPath, true);
                    UwpFileOperations.ReplaceFile(tempPath, path);
                }
                else File.Move(tempPath, path);
                _definitionsPrimaryInvalid = false;
                return true;
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
                MarfaCoreDiagnostics.Log("Automation definitions save failed; previous data retained: " + ex.Message);
                return false;
            }
        }

        private T DeserializeRuntimeState<T>(string json, T fallback, string key) where T : class
        {
            if (String.IsNullOrWhiteSpace(json)) return fallback;
            var parsed = JsonConvert.DeserializeObject<T>(json);
            if (parsed != null) return parsed;
            _runtimeStateNeedsBaseline = true;
            MarfaCoreDiagnostics.Log("Automation runtime state is null for " + key + "; baseline required.");
            return fallback;
        }

        private bool PersistEdgesLocked()
        {
            try
            {
                string[] values = {
                    JsonConvert.SerializeObject(_edges),
                    JsonConvert.SerializeObject(_durationStartedAt),
                    JsonConvert.SerializeObject(_durationFired),
                    JsonConvert.SerializeObject(_widgetOnSinceAt),
                    JsonConvert.SerializeObject(_conditionValues),
                    JsonConvert.SerializeObject(_awaitingTrueUpdates),
                    JsonConvert.SerializeObject(_widgetLastUpdatedAt)
                };
                // Validate every independent LocalSettings value before the
                // first write. This prevents a partial seven-key commit when
                // any one runtime dictionary grows beyond the platform limit.
                if (values.Any(value => value.Length > 6000))
                {
                    MarfaCoreDiagnostics.Log("Automation runtime state not saved: one state value exceeds the safe LocalSettings limit; previous committed state retained.");
                    return false;
                }
                var settings = ApplicationData.Current.LocalSettings.Values;
                settings[RuntimeKey] = values[0];
                settings[RuntimeKey + "_duration_started"] = values[1];
                settings[RuntimeKey + "_duration_fired"] = values[2];
                settings[RuntimeKey + "_widget_on_since"] = values[3];
                settings[RuntimeKey + "_condition_values"] = values[4];
                settings[RuntimeKey + "_awaiting_true"] = values[5];
                settings[RuntimeKey + "_widget_last_updated"] = values[6];
                // Commit marker is written last. A process death between any of
                // the seven LocalSettings writes is detected on the next launch.
                settings[RuntimeChecksumKey] = ComputeRuntimeChecksum(values);
                return true;
            }
            catch (Exception ex)
            {
                MarfaCoreDiagnostics.Log("Automation runtime state persistence failed: " + ex.Message);
                return false;
            }
        }

        private static string ComputeRuntimeChecksum(IEnumerable<string> values)
        {
            string payload = String.Join("\n", values ?? Enumerable.Empty<string>());
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(payload));
                return BitConverter.ToString(hash).Replace("-", "");
            }
        }

        private static bool IsOnValue(string value)
        {
            double number;
            string normalized = (value ?? "").Trim().Replace(',', '.');
            return Double.TryParse(normalized, NumberStyles.Any, CultureInfo.InvariantCulture, out number) &&
                !Double.IsNaN(number) && !Double.IsInfinity(number) && number > 0.0;
        }

        private static bool IsBinaryOnValue(string value)
        {
            double number;
            string normalized = (value ?? "").Trim().Replace(',', '.');
            return Double.TryParse(normalized, NumberStyles.Any, CultureInfo.InvariantCulture, out number) &&
                !Double.IsNaN(number) && !Double.IsInfinity(number) &&
                number == 1.0;
        }

        private static AutomationScenario Clone(AutomationScenario item)
        {
            return JsonConvert.DeserializeObject<AutomationScenario>(JsonConvert.SerializeObject(item));
        }
    }

    public sealed class HistoryImportResult
    {
        public int ImportedCount { get; set; }
        public int DuplicateCount { get; set; }
        public int RejectedCount { get; set; }
        public int FailedCount { get; set; }
    }

    public sealed class HistoryPoint
    {
        public long Timestamp { get; set; }
        public string DeviceId { get; set; }
        public string WidgetId { get; set; }
        public string RawValue { get; set; }
        public double Value { get; set; }
    }

    public sealed class HistoryOfflineInterval
    {
        public string DeviceId { get; set; }
        public long StartedAt { get; set; }
        public long? EndedAt { get; set; }
    }


    public sealed class HistoryGraphConfig
    {
        public string DeviceId { get; set; }
        public string WidgetId { get; set; }
        public string Mode { get; set; }
        public long IntervalMs { get; set; }
    }

    // File-backed telemetry history. MQTT callbacks only update the latest-value
    // cache; a sampler writes points at the configured interval, like Android.
    public sealed class HistoryStore : IDisposable
    {
        private const string FileName = "telemetry-history.jsonl";
        private readonly object _sync = new object();
        private readonly System.Collections.Generic.Dictionary<string, HistoryPoint> _latest =
            new System.Collections.Generic.Dictionary<string, HistoryPoint>(StringComparer.OrdinalIgnoreCase);
        private readonly System.Collections.Generic.List<HistoryPoint> _cache =
            new System.Collections.Generic.List<HistoryPoint>();
        private readonly System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<HistoryPoint>> _seriesCache =
            new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<HistoryPoint>>(StringComparer.Ordinal);
        private List<HistoryOfflineInterval> _offlineIntervals;
        private const string OfflineIntervalsKey = "history_offline_intervals_v1";
        private readonly System.Collections.Generic.Dictionary<string, long> _configuredLastRecorded =
            new System.Collections.Generic.Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        private readonly System.Collections.Generic.Dictionary<string, double> _configuredLastValue =
            new System.Collections.Generic.Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        private readonly System.Collections.Generic.List<HistoryGraphConfig> _graphConfigs =
            new System.Collections.Generic.List<HistoryGraphConfig>();
        private readonly System.Threading.SemaphoreSlim _fileGate = new System.Threading.SemaphoreSlim(1, 1);
        private System.Threading.Timer _sampler;
        private Windows.Storage.StorageFile _file;
        private bool _loaded;
        private bool _disposed;
        private int _sampleTickRunning;
        private int _samplePeriodMs = 10000;
        private int _retentionDays = 30;
        private long _displayPeriodMs = 86400000;
        private long _lastCompactAt;
        private long _lastAutoExportCheckAt;

        private static string HistorySeriesKey(string deviceId, string widgetId)
        {
            return (deviceId ?? "") + "\u001f" + (widgetId ?? "");
        }

        public HistoryStore()
        {
            try
            {
                var settings = Windows.Storage.ApplicationData.Current.LocalSettings.Values;
                if (settings.ContainsKey("history_sample_period_ms"))
                    Int32.TryParse(Convert.ToString(settings["history_sample_period_ms"]), out _samplePeriodMs);
                if (settings.ContainsKey("history_retention_days"))
                    Int32.TryParse(Convert.ToString(settings["history_retention_days"]), out _retentionDays);
                if (settings.ContainsKey("history_display_period_ms"))
                    Int64.TryParse(Convert.ToString(settings["history_display_period_ms"]), out _displayPeriodMs);
            }
            catch { }
            _samplePeriodMs = NormalizeSamplePeriod(_samplePeriodMs);
            _retentionDays = NormalizeRetention(_retentionDays);
            _displayPeriodMs = NormalizeDisplayPeriod(_displayPeriodMs);
            try
            {
                var raw = Convert.ToString(Windows.Storage.ApplicationData.Current.LocalSettings.Values["history_graph_configs"]);
                if (!String.IsNullOrWhiteSpace(raw))
                    foreach (var item in JArray.Parse(raw).OfType<JObject>())
                        _graphConfigs.Add(new HistoryGraphConfig {
                            DeviceId = (string)item["d"] ?? "", WidgetId = (string)item["w"] ?? "",
                            Mode = (string)item["m"] ?? "change_interval", IntervalMs = (long?)item["i"] ?? 1800000L
                        });
            }
            catch { }
            _sampler = new System.Threading.Timer(SampleTick, null, _samplePeriodMs, _samplePeriodMs);
        }

        public int SamplePeriodMs { get { lock (_sync) return _samplePeriodMs; } }
        public int RetentionDays { get { lock (_sync) return _retentionDays; } }
        public long DisplayPeriodMs { get { lock (_sync) return _displayPeriodMs; } }

        private static bool TryParseHistoryValue(string rawValue, out double number)
        {
            string normalized = (rawValue ?? "").Trim();
            if (Double.TryParse(normalized.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out number) &&
                !Double.IsNaN(number) && !Double.IsInfinity(number)) return true;
            switch (normalized.ToLowerInvariant())
            {
                case "on": case "true": case "yes": case "вкл": case "включено": number = 1; return true;
                case "off": case "false": case "no": case "выкл": case "выключено": number = 0; return true;
                default: number = 0; return false;
            }
        }

        public void UpdateLatest(string deviceId, string widgetId, string rawValue, long timestamp)
        {
            if (String.IsNullOrWhiteSpace(deviceId) || String.IsNullOrWhiteSpace(widgetId)) return;
            double number;
            if (!TryParseHistoryValue(rawValue, out number)) return;
            var point = new HistoryPoint {
                Timestamp = timestamp > 0 ? timestamp : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                DeviceId = deviceId, WidgetId = widgetId, RawValue = rawValue ?? "", Value = number
            };
            bool recordChange = false;
            lock (_sync)
            {
                _latest[deviceId + "/" + widgetId] = point;
                var config = _graphConfigs.FirstOrDefault(x => x.DeviceId == deviceId && x.WidgetId == widgetId);
                if (config != null && (config.Mode == "change" || config.Mode == "change_interval"))
                {
                    double previous;
                    recordChange = !_configuredLastValue.TryGetValue(deviceId + "/" + widgetId, out previous) || previous != number;
                    if (recordChange) { _configuredLastValue[deviceId + "/" + widgetId] = number; _configuredLastRecorded[deviceId + "/" + widgetId] = point.Timestamp; }
                }
            }
            if (recordChange) { var ignored = AppendPointAsync(point); }
        }

        public IList<HistoryGraphConfig> GraphConfigs()
        {
            lock (_sync) return _graphConfigs.Select(x => new HistoryGraphConfig {
                DeviceId = x.DeviceId, WidgetId = x.WidgetId, Mode = x.Mode, IntervalMs = x.IntervalMs
            }).ToList();
        }

        public void AddGraphConfig(HistoryGraphConfig config)
        {
            if (config == null || String.IsNullOrWhiteSpace(config.DeviceId) || String.IsNullOrWhiteSpace(config.WidgetId)) return;
            lock (_sync)
            {
                _graphConfigs.RemoveAll(x => x.DeviceId == config.DeviceId && x.WidgetId == config.WidgetId);
                _graphConfigs.Add(config);
                _configuredLastRecorded.Remove(config.DeviceId + "/" + config.WidgetId);
                _configuredLastValue.Remove(config.DeviceId + "/" + config.WidgetId);
                var array = new JArray(_graphConfigs.Select(x => new JObject {
                    ["d"] = x.DeviceId, ["w"] = x.WidgetId, ["m"] = x.Mode, ["i"] = x.IntervalMs
                }));
                string serialized = array.ToString(Formatting.None);
                if (serialized.Length <= 6000)
                    Windows.Storage.ApplicationData.Current.LocalSettings.Values["history_graph_configs"] = serialized;
                else
                    MarfaCoreDiagnostics.Log("History graph configuration was not saved: LocalSettings size limit; previous configuration preserved.");
            }
        }

        public void RemoveGraphConfig(string deviceId, string widgetId)
        {
            lock (_sync)
            {
                _graphConfigs.RemoveAll(x => x.DeviceId == deviceId && x.WidgetId == widgetId);
                _configuredLastRecorded.Remove(deviceId + "/" + widgetId);
                _configuredLastValue.Remove(deviceId + "/" + widgetId);
                var array = new JArray(_graphConfigs.Select(x => new JObject {
                    ["d"] = x.DeviceId, ["w"] = x.WidgetId, ["m"] = x.Mode, ["i"] = x.IntervalMs
                }));
                string serialized = array.ToString(Formatting.None);
                if (serialized.Length <= 6000)
                    Windows.Storage.ApplicationData.Current.LocalSettings.Values["history_graph_configs"] = serialized;
                else
                    MarfaCoreDiagnostics.Log("History graph configuration was not saved: LocalSettings size limit; previous configuration preserved.");
            }
        }

        public void SetSamplePeriod(int milliseconds)
        {
            int value = NormalizeSamplePeriod(milliseconds);
            lock (_sync) _samplePeriodMs = value;
            Windows.Storage.ApplicationData.Current.LocalSettings.Values["history_sample_period_ms"] = value;
            if (_sampler != null) _sampler.Change(value, value);
        }

        public void SetRetentionDays(int days)
        {
            int value = NormalizeRetention(days);
            lock (_sync) _retentionDays = value;
            Windows.Storage.ApplicationData.Current.LocalSettings.Values["history_retention_days"] = value;
            PruneCache();
            var ignored = CompactArchiveAsync();
        }

        public void SetDisplayPeriod(long milliseconds)
        {
            long value = NormalizeDisplayPeriod(milliseconds);
            lock (_sync) _displayPeriodMs = value;
            Windows.Storage.ApplicationData.Current.LocalSettings.Values["history_display_period_ms"] = value;
        }

        public long DisplaySince()
        {
            long period;
            lock (_sync) period = _displayPeriodMs;
            if (period == 0) return 0;
            if (period == 86400000)
            {
                DateTime now = DateTime.Now;
                return new DateTimeOffset(now.Year, now.Month, now.Day, 0, 0, 0, DateTimeOffset.Now.Offset).ToUnixTimeMilliseconds();
            }
            return DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - period;
        }

        public async Task<IList<HistoryPoint>> LoadAsync(string deviceId, string widgetId, long since)
        {
            await EnsureLoadedAsync();
            await _fileGate.WaitAsync();
            try
            {
                string text = await Windows.Storage.FileIO.ReadTextAsync(_file);
                var result = new System.Collections.Generic.List<HistoryPoint>();
                long cutoff = RetentionCutoff();
                foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        JObject json = JObject.Parse(line);
                        long timestamp = (long?)json["t"] ?? 0;
                        if (timestamp <= 0 || (cutoff > 0 && timestamp < cutoff) || (since > 0 && timestamp < since)) continue;
                        if ((string)json["d"] != deviceId || (string)json["w"] != widgetId) continue;
                        result.Add(new HistoryPoint {
                            Timestamp = timestamp, DeviceId = deviceId, WidgetId = widgetId,
                            RawValue = (string)json["r"] ?? "", Value = (double?)json["v"] ?? 0
                        });
                    }
                    catch { }
                }
                return result.OrderBy(p => p.Timestamp).TakeLastCompat(5000).ToList();
            }
            finally { _fileGate.Release(); }
        }

        public void RecordDeviceAvailability(string deviceId, bool online, long timestamp)
        {
            if (String.IsNullOrWhiteSpace(deviceId) || timestamp <= 0) return;
            lock (_sync)
            {
                if (_offlineIntervals == null)
                {
                    try
                    {
                        object raw;
                        string json = ApplicationData.Current.LocalSettings.Values.TryGetValue(OfflineIntervalsKey, out raw)
                            ? Convert.ToString(raw) : "[]";
                        _offlineIntervals = JsonConvert.DeserializeObject<List<HistoryOfflineInterval>>(json) ??
                            new List<HistoryOfflineInterval>();
                    }
                    catch { _offlineIntervals = new List<HistoryOfflineInterval>(); }
                }
                int openIndex = _offlineIntervals.FindLastIndex(item =>
                    String.Equals(item.DeviceId, deviceId, StringComparison.Ordinal) && !item.EndedAt.HasValue);
                if (!online)
                {
                    if (openIndex >= 0) return;
                    _offlineIntervals.Add(new HistoryOfflineInterval { DeviceId = deviceId, StartedAt = timestamp });
                    // A value received before OFFLINE must never be sampled as a new measurement.
                    foreach (string key in _latest.Keys.Where(key => key.StartsWith(deviceId + "/", StringComparison.Ordinal)).ToList())
                        _latest.Remove(key);
                    foreach (string key in _configuredLastRecorded.Keys.Where(key => key.StartsWith(deviceId + "/", StringComparison.Ordinal)).ToList())
                        _configuredLastRecorded.Remove(key);
                    foreach (string key in _configuredLastValue.Keys.Where(key => key.StartsWith(deviceId + "/", StringComparison.Ordinal)).ToList())
                        _configuredLastValue.Remove(key);
                }
                else
                {
                    if (openIndex < 0) return;
                    var open = _offlineIntervals[openIndex];
                    open.EndedAt = Math.Max(open.StartedAt, timestamp);
                }
                int retention = RetentionDays;
                long cutoff = retention > 0
                    ? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - retention * 86400000L : 0L;
                _offlineIntervals.RemoveAll(item => item.EndedAt.HasValue && cutoff > 0 && item.EndedAt.Value < cutoff);
                try { ApplicationData.Current.LocalSettings.Values[OfflineIntervalsKey] = JsonConvert.SerializeObject(_offlineIntervals); }
                catch { }
            }
        }

        public IList<HistoryOfflineInterval> OfflineIntervals(string deviceId, long since)
        {
            lock (_sync)
            {
                if (_offlineIntervals == null)
                {
                    try
                    {
                        object raw;
                        string json = ApplicationData.Current.LocalSettings.Values.TryGetValue(OfflineIntervalsKey, out raw)
                            ? Convert.ToString(raw) : "[]";
                        _offlineIntervals = JsonConvert.DeserializeObject<List<HistoryOfflineInterval>>(json) ??
                            new List<HistoryOfflineInterval>();
                    }
                    catch { _offlineIntervals = new List<HistoryOfflineInterval>(); }
                }
                long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long cutoff = RetentionDays > 0 ? now - RetentionDays * 86400000L : 0L;
                return _offlineIntervals.Where(item =>
                    String.Equals(item.DeviceId, deviceId, StringComparison.Ordinal) &&
                    (cutoff <= 0 || !item.EndedAt.HasValue || item.EndedAt.Value >= cutoff) &&
                    (item.EndedAt ?? now) >= since).Select(item => new HistoryOfflineInterval {
                        DeviceId = item.DeviceId, StartedAt = item.StartedAt, EndedAt = item.EndedAt
                    }).ToList();
            }
        }

        private static IList<HistoryPoint> SampleDisplayPoints(IList<HistoryPoint> points, long periodMs)
        {
            if (points == null || points.Count < 2 || periodMs <= 0) return points ?? new List<HistoryPoint>();
            var sampled = new List<HistoryPoint>();
            int currentIndex = 0;
            sampled.Add(points[currentIndex]);
            while (currentIndex < points.Count - 1)
            {
                long currentTimestamp = points[currentIndex].Timestamp;
                long target = currentTimestamp > Int64.MaxValue - periodMs
                    ? Int64.MaxValue : currentTimestamp + periodMs;
                int firstLater = currentIndex + 1;
                while (firstLater < points.Count && points[firstLater].Timestamp <= currentTimestamp)
                    firstLater++;
                if (firstLater >= points.Count) break;
                int low = firstLater, high = points.Count;
                while (low < high)
                {
                    int middle = low + (high - low) / 2;
                    if (points[middle].Timestamp < target) low = middle + 1;
                    else high = middle;
                }
                int afterIndex = low;
                int beforeIndex = afterIndex - 1;
                int nextIndex;
                if (afterIndex >= points.Count) nextIndex = points.Count - 1;
                else if (beforeIndex < firstLater) nextIndex = afterIndex;
                else
                {
                    long beforeDistance = target - points[beforeIndex].Timestamp;
                    long afterDistance = points[afterIndex].Timestamp - target;
                    nextIndex = beforeDistance <= afterDistance ? beforeIndex : afterIndex;
                }
                if (nextIndex <= currentIndex || points[nextIndex].Timestamp <= currentTimestamp) break;
                sampled.Add(points[nextIndex]);
                currentIndex = nextIndex;
            }
            return sampled;
        }

        public async Task<IDictionary<Tuple<string, string>, IList<HistoryPoint>>> LoadManyAsync(
            IEnumerable<Tuple<string, string>> members, long since, int limit = 1200, int samplePeriodMs = 10000)
        {
            await EnsureLoadedAsync();
            var requested = new HashSet<Tuple<string, string>>(members ?? Enumerable.Empty<Tuple<string, string>>());
            var result = requested.ToDictionary(key => key, key => (IList<HistoryPoint>)new System.Collections.Generic.List<HistoryPoint>());
            if (requested.Count == 0) return result;

            // Read the complete retained archive for the requested series. The runtime
            // chart cache is intentionally bounded, so sampling it would silently lose
            // older intervals before the time-based reduction could run.
            await _fileGate.WaitAsync();
            try
            {
                string text = await Windows.Storage.FileIO.ReadTextAsync(_file);
                long cutoff = RetentionCutoff();
                var collected = requested.ToDictionary(
                    key => key, key => new List<HistoryPoint>());
                foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        JObject json = JObject.Parse(line);
                        long timestamp = (long?)json["t"] ?? 0;
                        if (timestamp <= 0 || (cutoff > 0 && timestamp < cutoff) ||
                            (since > 0 && timestamp < since)) continue;
                        string deviceId = (string)json["d"] ?? "";
                        string widgetId = (string)json["w"] ?? "";
                        var key = Tuple.Create(deviceId, widgetId);
                        List<HistoryPoint> series;
                        if (!collected.TryGetValue(key, out series)) continue;
                        series.Add(new HistoryPoint {
                            Timestamp = timestamp, DeviceId = deviceId, WidgetId = widgetId,
                            RawValue = (string)json["r"] ?? "", Value = (double?)json["v"] ?? 0
                        });
                    }
                    catch { }
                }

                int safeLimit = Math.Max(1, limit);
                foreach (var member in requested)
                {
                    var ordered = collected[member].OrderBy(point => point.Timestamp).ToList();
                    var sampled = SampleDisplayPoints(ordered, Math.Max(1, samplePeriodMs));
                    result[member] = sampled.TakeLastCompat(safeLimit).ToList();
                }
            }
            finally { _fileGate.Release(); }
            return result;
        }

        public async Task<IList<HistoryPoint>> LoadRangeAsync(long since, long until)
        {
            await EnsureLoadedAsync();
            await _fileGate.WaitAsync();
            try
            {
                string text = await Windows.Storage.FileIO.ReadTextAsync(_file);
                long cutoff = RetentionCutoff();
                var result = new System.Collections.Generic.List<HistoryPoint>();
                foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        JObject json = JObject.Parse(line);
                        long timestamp = (long?)json["t"] ?? 0;
                        if (timestamp <= 0 || (cutoff > 0 && timestamp < cutoff) ||
                            (since > 0 && timestamp < since) || (until > 0 && timestamp > until)) continue;
                        result.Add(new HistoryPoint {
                            Timestamp = timestamp,
                            DeviceId = (string)json["d"] ?? "",
                            WidgetId = (string)json["w"] ?? "",
                            RawValue = (string)json["r"] ?? "",
                            Value = (double?)json["v"] ?? 0
                        });
                    }
                    catch { }
                }
                return result.OrderBy(point => point.Timestamp).ToList();
            }
            finally { _fileGate.Release(); }
        }

        private static string HistoryPointIdentity(HistoryPoint point)
        {
            return point.Timestamp.ToString(CultureInfo.InvariantCulture) + "\u0000" +
                BitConverter.DoubleToInt64Bits(point.Value).ToString(CultureInfo.InvariantCulture) + "\u0000" +
                (point.RawValue ?? "");
        }

        // Exact transfer read: deliberately no graph/display point cap.
        public async Task<IList<HistoryPoint>> ReadRangeExactAsync(string deviceId, string widgetId, long since, long until)
        {
            if (String.IsNullOrWhiteSpace(deviceId) || String.IsNullOrWhiteSpace(widgetId) ||
                since < 0 || until < since) return new List<HistoryPoint>();
            await EnsureLoadedAsync();
            await _fileGate.WaitAsync();
            try
            {
                string text = await Windows.Storage.FileIO.ReadTextAsync(_file);
                long cutoff = RetentionCutoff();
                var result = new List<HistoryPoint>();
                foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        JObject json = JObject.Parse(line);
                        long timestamp = (long?)json["t"] ?? 0;
                        if (timestamp <= 0 || timestamp < since || timestamp > until ||
                            (cutoff > 0 && timestamp < cutoff) ||
                            !String.Equals((string)json["d"], deviceId, StringComparison.Ordinal) ||
                            !String.Equals((string)json["w"], widgetId, StringComparison.Ordinal)) continue;
                        result.Add(new HistoryPoint {
                            Timestamp = timestamp, DeviceId = deviceId, WidgetId = widgetId,
                            RawValue = (string)json["r"] ?? "", Value = (double?)json["v"] ?? 0
                        });
                    }
                    catch { }
                }
                return result.OrderBy(point => point.Timestamp).ToList();
            }
            finally { _fileGate.Release(); }
        }

        private static async Task<StorageFile> GetHistorySyncStagingFileAsync(string requestId, bool create)
        {
            Guid parsed;
            if (!Guid.TryParse(requestId, out parsed)) throw new ArgumentException("Invalid History Sync staging request ID.");
            var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(
                "history_sync_staging", CreationCollisionOption.OpenIfExists);
            string name = parsed.ToString("N") + ".jsonl";
            if (!create) return await folder.GetFileAsync(name);
            return await folder.CreateFileAsync(name, CreationCollisionOption.OpenIfExists);
        }

        // Stage each verified chunk durably without exposing it to graph readers.
        public async Task<bool> StagePointsAsync(string requestId, IList<HistoryPoint> points)
        {
            if (points == null || points.Count == 0) return true;
            try
            {
                var file = await GetHistorySyncStagingFileAsync(requestId, true);
                var builder = new StringBuilder();
                foreach (var point in points)
                    builder.Append(new JObject {
                        ["t"] = point.Timestamp, ["d"] = point.DeviceId, ["w"] = point.WidgetId,
                        ["r"] = point.RawValue ?? "", ["v"] = point.Value
                    }.ToString(Formatting.None)).Append('\n');
                await Windows.Storage.FileIO.AppendTextAsync(file, builder.ToString());
                return true;
            }
            catch (Exception ex)
            {
                MarfaCoreDiagnostics.Log("History Sync staging failed: " + ex.Message);
                return false;
            }
        }

        public async Task<IList<HistoryPoint>> ReadStagedPointsAsync(string requestId)
        {
            var result = new List<HistoryPoint>();
            try
            {
                var file = await GetHistorySyncStagingFileAsync(requestId, false);
                string text = await Windows.Storage.FileIO.ReadTextAsync(file);
                foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        JObject json = JObject.Parse(line);
                        result.Add(new HistoryPoint {
                            Timestamp = (long?)json["t"] ?? 0,
                            DeviceId = (string)json["d"] ?? "",
                            WidgetId = (string)json["w"] ?? "",
                            RawValue = (string)json["r"] ?? "",
                            Value = (double?)json["v"] ?? Double.NaN
                        });
                    }
                    catch { }
                }
            }
            catch (FileNotFoundException) { }
            catch (Exception ex) { MarfaCoreDiagnostics.Log("History Sync staging read failed: " + ex.Message); }
            return result;
        }

        public async Task DeleteStagedPointsAsync(string requestId)
        {
            try
            {
                var file = await GetHistorySyncStagingFileAsync(requestId, false);
                await file.DeleteAsync();
            }
            catch (FileNotFoundException) { }
            catch (Exception ex) { MarfaCoreDiagnostics.Log("History Sync staging cleanup failed: " + ex.Message); }
        }

        // Import is serialized with local sampling and other imports; partial writes remain retry-safe.
        public async Task<HistoryImportResult> ImportPointsAsync(IList<HistoryPoint> incoming)
        {
            var result = new HistoryImportResult();
            if (incoming == null || incoming.Count == 0) return result;
            var valid = incoming.Where(point => point != null && point.Timestamp > 0 &&
                !String.IsNullOrWhiteSpace(point.DeviceId) && !String.IsNullOrWhiteSpace(point.WidgetId) &&
                !Double.IsNaN(point.Value) && !Double.IsInfinity(point.Value) &&
                (point.RawValue ?? "").Length <= 4096).ToList();
            result.RejectedCount = incoming.Count - valid.Count;
            if (valid.Count == 0) return result;
            await EnsureLoadedAsync();
            await _fileGate.WaitAsync();
            try
            {
                string text = await Windows.Storage.FileIO.ReadTextAsync(_file);
                var identities = new HashSet<string>(StringComparer.Ordinal);
                foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        JObject json = JObject.Parse(line);
                        var point = new HistoryPoint {
                            Timestamp = (long?)json["t"] ?? 0,
                            DeviceId = (string)json["d"] ?? "",
                            WidgetId = (string)json["w"] ?? "",
                            RawValue = (string)json["r"] ?? "",
                            Value = (double?)json["v"] ?? 0
                        };
                        if (point.Timestamp > 0) identities.Add(point.DeviceId + "\u001f" + point.WidgetId + "\u001f" + HistoryPointIdentity(point));
                    }
                    catch { }
                }
                var accepted = new List<HistoryPoint>();
                foreach (var point in valid.OrderBy(point => point.Timestamp))
                {
                    string key = point.DeviceId + "\u001f" + point.WidgetId + "\u001f" + HistoryPointIdentity(point);
                    if (identities.Add(key)) accepted.Add(point); else result.DuplicateCount++;
                }
                if (accepted.Count == 0) return result;
                var builder = new StringBuilder();
                foreach (var point in accepted)
                    builder.Append(new JObject {
                        ["t"] = point.Timestamp, ["d"] = point.DeviceId, ["w"] = point.WidgetId,
                        ["r"] = point.RawValue ?? "", ["v"] = point.Value
                    }.ToString(Formatting.None)).Append('\n');
                await Windows.Storage.FileIO.AppendTextAsync(_file, builder.ToString());
                result.ImportedCount = accepted.Count;
                lock (_sync)
                {
                    _loaded = false;
                    _cache.Clear();
                    _seriesCache.Clear();
                }
            }
            catch (Exception ex)
            {
                result.FailedCount = valid.Count - result.ImportedCount;
                MarfaCoreDiagnostics.Log("History Sync import failed: " + ex.Message);
            }
            finally { _fileGate.Release(); }
            return result;
        }

        public async Task MigrateLegacyDeviceIdsAsync(string profileId, IList<string> rawDeviceIds)
        {
            if (String.IsNullOrWhiteSpace(profileId) || rawDeviceIds == null || rawDeviceIds.Count == 0) return;
            var map = rawDeviceIds.Where(id => !String.IsNullOrWhiteSpace(id))
                .Distinct(StringComparer.Ordinal).ToDictionary(id => id, id => profileId + "::" + id, StringComparer.Ordinal);
            if (map.Count == 0) return;
            await EnsureLoadedAsync();
            await _fileGate.WaitAsync();
            try
            {
                string text = await Windows.Storage.FileIO.ReadTextAsync(_file);
                var output = new List<string>();
                bool changed = false;
                foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        JObject json = JObject.Parse(line);
                        string deviceId = (string)json["d"] ?? "";
                        string qualified;
                        if (map.TryGetValue(deviceId, out qualified))
                        {
                            json["d"] = qualified;
                            changed = true;
                        }
                        output.Add(json.ToString(Formatting.None));
                    }
                    catch { }
                }

                // Preflight serialized LocalSettings values before changing the archive
                // or in-memory state. A value beyond the platform limit must not abort
                // the whole migration halfway through.
                List<HistoryOfflineInterval> migratedIntervals;
                string intervalsJson;
                List<HistoryGraphConfig> migratedConfigs;
                string configsJson;
                lock (_sync)
                {
                    if (_offlineIntervals == null)
                    {
                        object raw;
                        string stored = ApplicationData.Current.LocalSettings.Values.TryGetValue(OfflineIntervalsKey, out raw)
                            ? Convert.ToString(raw) : "[]";
                        _offlineIntervals = JsonConvert.DeserializeObject<List<HistoryOfflineInterval>>(stored) ?? new List<HistoryOfflineInterval>();
                    }
                    migratedIntervals = _offlineIntervals.Select(interval =>
                    {
                        string qualified;
                        return new HistoryOfflineInterval
                        {
                            DeviceId = map.TryGetValue(interval.DeviceId, out qualified) ? qualified : interval.DeviceId,
                            StartedAt = interval.StartedAt,
                            EndedAt = interval.EndedAt
                        };
                    }).ToList();
                    intervalsJson = JsonConvert.SerializeObject(migratedIntervals);
                    migratedConfigs = _graphConfigs.Select(config =>
                    {
                        string qualified;
                        return new HistoryGraphConfig
                        {
                            DeviceId = map.TryGetValue(config.DeviceId, out qualified) ? qualified : config.DeviceId,
                            WidgetId = config.WidgetId,
                            Mode = config.Mode,
                            IntervalMs = config.IntervalMs
                        };
                    }).ToList();
                    configsJson = new JArray(migratedConfigs.Select(x => new JObject {
                        ["d"] = x.DeviceId, ["w"] = x.WidgetId, ["m"] = x.Mode, ["i"] = x.IntervalMs
                    })).ToString(Formatting.None);
                }

                bool intervalsFit = Encoding.UTF8.GetByteCount(intervalsJson) <= 6000;
                bool configsFit = Encoding.UTF8.GetByteCount(configsJson) <= 6000;
                if (changed)
                {
                    await Windows.Storage.FileIO.WriteTextAsync(_file, String.Join("\n", output) + (output.Count > 0 ? "\n" : ""));
                    lock (_sync) { _loaded = false; _cache.Clear(); _seriesCache.Clear(); }
                }
                lock (_sync)
                {
                    if (intervalsFit)
                    {
                        ApplicationData.Current.LocalSettings.Values[OfflineIntervalsKey] = intervalsJson;
                        _offlineIntervals = migratedIntervals;
                    }
                    else
                    {
                        MarfaCoreDiagnostics.Log("History offline interval migration deferred: LocalSettings value exceeds safe limit; legacy IDs remain readable.");
                    }

                    if (configsFit)
                    {
                        ApplicationData.Current.LocalSettings.Values["history_graph_configs"] = configsJson;
                        _graphConfigs.Clear();
                        _graphConfigs.AddRange(migratedConfigs);
                    }
                    else
                    {
                        MarfaCoreDiagnostics.Log("History graph configuration migration deferred: LocalSettings value exceeds safe limit; previous settings preserved.");
                    }

                    foreach (string rawId in map.Keys)
                    {
                        foreach (string key in _latest.Keys.Where(key => key.StartsWith(rawId + "/", StringComparison.Ordinal)).ToList())
                        {
                            var point = _latest[key]; _latest.Remove(key);
                            point.DeviceId = map[rawId]; _latest[point.DeviceId + "/" + point.WidgetId] = point;
                        }
                    }
                }
            }
            catch (Exception ex) { MarfaCoreDiagnostics.Log("History profile migration failed: " + ex.Message); }
            finally { _fileGate.Release(); }
        }

        public async Task<int> CountAsync()
        {
            await EnsureLoadedAsync();
            lock (_sync) return _cache.Count;
        }

        public async Task<int> PruneBeforeAsync(long cutoffTimestamp)
        {
            if (cutoffTimestamp <= 0) return 0;
            await EnsureLoadedAsync();
            await _fileGate.WaitAsync();
            try
            {
                string text = await Windows.Storage.FileIO.ReadTextAsync(_file);
                var kept = new System.Collections.Generic.List<string>();
                int removed = 0;
                foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        JObject json = JObject.Parse(line);
                        long timestamp = (long?)json["t"] ?? 0;
                        if (timestamp > 0 && timestamp < cutoffTimestamp) { removed++; continue; }
                        if (timestamp > 0) kept.Add(line);
                    }
                    catch { }
                }
                await Windows.Storage.FileIO.WriteTextAsync(_file,
                    String.Join("\n", kept) + (kept.Count > 0 ? "\n" : ""));
                lock (_sync)
                {
                    _cache.RemoveAll(point => point.Timestamp < cutoffTimestamp);
                    foreach (var series in _seriesCache.Values)
                        series.RemoveAll(point => point.Timestamp < cutoffTimestamp);
                }
                return removed;
            }
            finally { _fileGate.Release(); }
        }

        public async Task ClearAsync()
        {
            await EnsureLoadedAsync();
            await _fileGate.WaitAsync();
            try
            {
                lock (_sync)
                {
                    _cache.Clear(); _latest.Clear(); _seriesCache.Clear();
                    _offlineIntervals = new List<HistoryOfflineInterval>();
                    try { ApplicationData.Current.LocalSettings.Values.Remove(OfflineIntervalsKey); } catch { }
                }
                if (_file != null) await Windows.Storage.FileIO.WriteTextAsync(_file, "");
            }
            finally { _fileGate.Release(); }
        }

        private async Task EnsureLoadedAsync()
        {
            if (_loaded) return;
            await _fileGate.WaitAsync();
            try
            {
                if (_loaded) return;
                var folder = await Windows.Storage.ApplicationData.Current.LocalFolder.CreateFolderAsync(
                    "history", Windows.Storage.CreationCollisionOption.OpenIfExists);
                _file = await folder.CreateFileAsync(FileName, Windows.Storage.CreationCollisionOption.OpenIfExists);
                string text = await Windows.Storage.FileIO.ReadTextAsync(_file);
                long cutoff = RetentionCutoff();
                var loaded = new System.Collections.Generic.List<HistoryPoint>();
                foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    try
                    {
                        JObject json = JObject.Parse(line);
                        var point = new HistoryPoint {
                            Timestamp = (long?)json["t"] ?? 0,
                            DeviceId = (string)json["d"] ?? "",
                            WidgetId = (string)json["w"] ?? "",
                            RawValue = (string)json["r"] ?? "",
                            Value = (double?)json["v"] ?? 0
                        };
                        if (point.Timestamp > 0 && (cutoff == 0 || point.Timestamp >= cutoff))
                            loaded.Add(point);
                    }
                    catch { }
                }
                lock (_sync)
                {
                    _cache.Clear();
                    _cache.AddRange(loaded.OrderBy(p => p.Timestamp).TakeLastCompat(5000));
                    _seriesCache.Clear();
                    foreach (var group in loaded.GroupBy(point => HistorySeriesKey(point.DeviceId, point.WidgetId)))
                        _seriesCache[group.Key] = group.OrderBy(point => point.Timestamp).TakeLastCompat(1200).ToList();
                }
                if (cutoff > 0)
                {
                    var compacted = loaded.OrderBy(p => p.Timestamp).Select(point => new JObject {
                        ["t"] = point.Timestamp, ["d"] = point.DeviceId, ["w"] = point.WidgetId,
                        ["r"] = point.RawValue, ["v"] = point.Value
                    }.ToString(Formatting.None));
                    await Windows.Storage.FileIO.WriteTextAsync(_file, String.Join("\n", compacted) + "\n");
                }
                _loaded = true;
            }
            finally { _fileGate.Release(); }
        }

        private async void SampleTick(object state)
        {
            if (_disposed || System.Threading.Interlocked.Exchange(ref _sampleTickRunning, 1) != 0)
                return;
            try
            {
                await SampleTickAsync();
            }
            catch (Exception ex)
            {
                MarfaCoreDiagnostics.Log("History sampler failed: " + ex.Message);
            }
            finally
            {
                System.Threading.Interlocked.Exchange(ref _sampleTickRunning, 0);
            }
        }

        private async Task SampleTickAsync()
        {
            if (_disposed) return;
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            System.Collections.Generic.List<HistoryPoint> points;
            lock (_sync)
            {
                points = _latest.Values.Select(p => new HistoryPoint {
                    Timestamp = now, DeviceId = p.DeviceId, WidgetId = p.WidgetId,
                    RawValue = p.RawValue, Value = p.Value
                }).ToList();
                foreach (var config in _graphConfigs.Where(x => x.Mode == "interval" || x.Mode == "change" || x.Mode == "change_interval"))
                {
                    HistoryPoint current;
                    if (!_latest.TryGetValue(config.DeviceId + "/" + config.WidgetId, out current)) continue;
                    long last;
                    if (!_configuredLastRecorded.TryGetValue(config.DeviceId + "/" + config.WidgetId, out last) || now - last >= config.IntervalMs)
                    {
                        points.Add(new HistoryPoint { Timestamp = now, DeviceId = current.DeviceId, WidgetId = current.WidgetId, RawValue = current.RawValue, Value = current.Value });
                        _configuredLastRecorded[config.DeviceId + "/" + config.WidgetId] = now;
                        _configuredLastValue[config.DeviceId + "/" + config.WidgetId] = current.Value;
                    }
                }
            }
            await TryAutoExportWordAsync(now);
            if (points.Count == 0) return;
            foreach (var point in points)
            {
                if (_disposed) return;
                await AppendPointAsync(point);
            }
            if (RetentionDays > 0 && now - _lastCompactAt > 21600000L)
            {
                _lastCompactAt = now;
                await CompactArchiveAsync();
            }
        }

        private async Task TryAutoExportWordAsync(long now)
        {
            if (now - _lastAutoExportCheckAt < 60000L) return;
            _lastAutoExportCheckAt = now;
            int period = 0;
            long lastExportAt = 0;
            try
            {
                object raw;
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue("history_auto_word_export_period", out raw))
                    Int32.TryParse(Convert.ToString(raw), out period);
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue("history_auto_word_export_last_time", out raw))
                    Int64.TryParse(Convert.ToString(raw), out lastExportAt);
            }
            catch { }
            period = Math.Max(0, Math.Min(3, period));
            if (period == 0) return;
            long interval = period == 1 ? 86400000L : period == 2 ? 604800000L : 2592000000L;
            if (lastExportAt > 0 && now - lastExportAt < interval) return;

            long since = now - interval;
            if (period == 3)
            {
                DateTime localNow = DateTime.Now;
                DateTime previousMonth = localNow.AddMonths(-1);
                since = new DateTimeOffset(previousMonth, TimeZoneInfo.Local.GetUtcOffset(previousMonth)).ToUnixTimeMilliseconds();
            }
            var points = await LoadRangeAsync(since, now);
            if (points.Count == 0) return;
            try
            {
                var folder = await ApplicationData.Current.LocalFolder.CreateFolderAsync(
                    "history-word-exports", CreationCollisionOption.OpenIfExists);
                string suffix = period == 1 ? "day" : period == 2 ? "week" : "month";
                var file = await folder.CreateFileAsync(
                    "history_" + suffix + "_" + DateTime.Now.ToString("yyyyMMdd-HHmm") + ".docx",
                    CreationCollisionOption.GenerateUniqueName);
                using (var stream = await file.OpenStreamForWriteAsync())
                {
                    stream.SetLength(0);
                    using (var archive = new ZipArchive(stream, ZipArchiveMode.Create))
                    {
                        WriteAutoDocxEntry(archive, "[Content_Types].xml",
                            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                            "<Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\">" +
                            "<Default Extension=\"rels\" ContentType=\"application/vnd.openxmlformats-package.relationships+xml\"/>" +
                            "<Default Extension=\"xml\" ContentType=\"application/xml\"/>" +
                            "<Override PartName=\"/word/document.xml\" ContentType=\"application/vnd.openxmlformats-officedocument.wordprocessingml.document.main+xml\"/>" +
                            "</Types>");
                        WriteAutoDocxEntry(archive, "_rels/.rels",
                            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\">" +
                            "<Relationship Id=\"rId1\" Type=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument\" Target=\"word/document.xml\"/>" +
                            "</Relationships>");
                        WriteAutoDocxEntry(archive, "word/_rels/document.xml.rels",
                            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                            "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"/>");
                        var body = new StringBuilder();
                        body.Append(AutoDocxParagraph("ESP32 AI Control — история измерений"));
                        body.Append(AutoDocxParagraph("Автоматический экспорт: " + DateTimeOffset.FromUnixTimeMilliseconds(since).ToLocalTime().ToString("dd.MM.yyyy HH:mm") +
                            " — " + DateTimeOffset.FromUnixTimeMilliseconds(now).ToLocalTime().ToString("dd.MM.yyyy HH:mm")));
                        body.Append(AutoDocxParagraph("Измерений: " + points.Count.ToString(CultureInfo.InvariantCulture)));
                        foreach (var group in points.GroupBy(point => Tuple.Create(point.DeviceId, point.WidgetId))
                            .OrderBy(group => group.Key.Item1 + "/" + group.Key.Item2))
                        {
                            body.Append(AutoDocxParagraph("Устройство: " + group.Key.Item1));
                            body.Append(AutoDocxParagraph("Элемент: " + group.Key.Item2));
                            body.Append("<w:tbl><w:tblPr><w:tblBorders><w:top w:val=\"single\" w:sz=\"4\"/><w:left w:val=\"single\" w:sz=\"4\"/><w:bottom w:val=\"single\" w:sz=\"4\"/><w:right w:val=\"single\" w:sz=\"4\"/><w:insideH w:val=\"single\" w:sz=\"4\"/><w:insideV w:val=\"single\" w:sz=\"4\"/></w:tblBorders></w:tblPr>");
                            body.Append("<w:tr><w:tc>" + AutoDocxParagraph("Время") + "</w:tc><w:tc>" + AutoDocxParagraph("Значение") + "</w:tc></w:tr>");
                            foreach (var point in group.OrderBy(point => point.Timestamp))
                                body.Append("<w:tr><w:tc>" + AutoDocxParagraph(DateTimeOffset.FromUnixTimeMilliseconds(point.Timestamp).ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss")) +
                                    "</w:tc><w:tc>" + AutoDocxParagraph(String.IsNullOrEmpty(point.RawValue) ? point.Value.ToString("0.###", CultureInfo.InvariantCulture) : point.RawValue) +
                                    "</w:tc></w:tr>");
                            body.Append("</w:tbl>");
                        }
                        WriteAutoDocxEntry(archive, "word/document.xml",
                            "<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?>" +
                            "<w:document xmlns:w=\"http://schemas.openxmlformats.org/wordprocessingml/2006/main\"><w:body>" +
                            body + "<w:sectPr><w:pgSz w:w=\"11906\" w:h=\"16838\"/><w:pgMar w:top=\"1134\" w:right=\"1134\" w:bottom=\"1134\" w:left=\"1134\"/></w:sectPr>" +
                            "</w:body></w:document>");
                    }
                }
                ApplicationData.Current.LocalSettings.Values["history_auto_word_export_last_time"] = now;
                MarfaCoreDiagnostics.Log("History Word auto export completed: " + file.Name + ", points=" + points.Count);
            }
            catch (Exception ex)
            {
                MarfaCoreDiagnostics.Log("History Word auto export failed: " + ex.Message);
            }
        }

        private static void WriteAutoDocxEntry(ZipArchive archive, string name, string content)
        {
            var entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using (var output = entry.Open())
            using (var writer = new StreamWriter(output, new UTF8Encoding(false)))
                writer.Write(content);
        }

        private static string AutoDocxParagraph(string value)
        {
            string escaped = (value ?? "").Replace("&", "&amp;").Replace("<", "&lt;")
                .Replace(">", "&gt;").Replace("\"", "&quot;").Replace("'", "&apos;");
            return "<w:p><w:r><w:t xml:space=\"preserve\">" + escaped + "</w:t></w:r></w:p>";
        }

        private async Task AppendPointAsync(HistoryPoint point)
        {
            await EnsureLoadedAsync();
            await _fileGate.WaitAsync();
            try
            {
                lock (_sync)
                {
                    _cache.Add(point);
                    if (_cache.Count > 5000) _cache.RemoveRange(0, _cache.Count - 5000);
                    string seriesKey = HistorySeriesKey(point.DeviceId, point.WidgetId);
                    System.Collections.Generic.List<HistoryPoint> series;
                    if (!_seriesCache.TryGetValue(seriesKey, out series))
                    {
                        series = new System.Collections.Generic.List<HistoryPoint>();
                        _seriesCache[seriesKey] = series;
                    }
                    series.Add(point);
                    series.Sort((left, right) => left.Timestamp.CompareTo(right.Timestamp));
                    if (series.Count > 1200) series.RemoveRange(0, series.Count - 1200);
                }
                JObject json = new JObject {
                    ["t"] = point.Timestamp, ["d"] = point.DeviceId,
                    ["w"] = point.WidgetId, ["r"] = point.RawValue, ["v"] = point.Value
                };
                await Windows.Storage.FileIO.AppendTextAsync(_file, json.ToString(Formatting.None) + "\n");
                PruneCache();
            }
            finally { _fileGate.Release(); }
        }

        private async Task CompactArchiveAsync()
        {
            try
            {
                await EnsureLoadedAsync();
                await _fileGate.WaitAsync();
                try
                {
                    string text = await Windows.Storage.FileIO.ReadTextAsync(_file);
                    long cutoff = RetentionCutoff();
                    var kept = new System.Collections.Generic.List<string>();
                    foreach (string line in text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
                    {
                        try
                        {
                            JObject json = JObject.Parse(line);
                            long timestamp = (long?)json["t"] ?? 0;
                            if (cutoff == 0 || timestamp >= cutoff) kept.Add(line);
                        }
                        catch { }
                    }
                    await Windows.Storage.FileIO.WriteTextAsync(_file, String.Join("\n", kept) + (kept.Count > 0 ? "\n" : ""));
                }
                finally { _fileGate.Release(); }
            }
            catch { }
        }

        private void PruneCache()
        {
            long cutoff = RetentionCutoff();
            if (cutoff == 0) return;
            lock (_sync)
            {
                _cache.RemoveAll(p => p.Timestamp < cutoff);
                if (_cache.Count > 5000) _cache.RemoveRange(0, _cache.Count - 5000);
                foreach (var series in _seriesCache.Values)
                    series.RemoveAll(point => point.Timestamp < cutoff);
            }
            // The archive is filtered again when it is loaded; runtime cache stays bounded.
        }

        private long RetentionCutoff()
        {
            int days;
            lock (_sync) days = _retentionDays;
            return days <= 0 ? 0 : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - days * 86400000L;
        }

        private static int NormalizeSamplePeriod(int value)
        {
            int[] values = { 1000, 5000, 10000, 30000, 60000, 300000, 600000, 1800000, 3600000 };
            return values.OrderBy(x => Math.Abs((long)x - value)).First();
        }

        private static int NormalizeRetention(int value)
        {
            int[] values = { 1, 3, 7, 14, 30, 90, 180, 365, 0 };
            return values.OrderBy(x => Math.Abs((long)x - value)).First();
        }

        private static long NormalizeDisplayPeriod(long value)
        {
            long[] values = { 3600000L, 21600000L, 43200000L, 86400000L, 259200000L, 604800000L, 2592000000L, 0L };
            return values.OrderBy(x => Math.Abs(x - value)).First();
        }

        public void Dispose()
        {
            _disposed = true;
            if (_sampler != null) { _sampler.Dispose(); _sampler = null; }
            _fileGate.Dispose();
        }
    }

    internal static class HistoryListCompat
    {
        public static IEnumerable<T> TakeLastCompat<T>(this IEnumerable<T> source, int count)
        {
            var list = source as IList<T> ?? source.ToList();
            return list.Skip(Math.Max(0, list.Count - count));
        }
    }
}

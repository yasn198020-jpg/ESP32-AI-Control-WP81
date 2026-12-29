using System;
using System.Collections.Generic;
using System.Threading;
using ESP32AIControl.WP81.Core.Protocol;
using ESP32AIControl.WP81.Models;
using Windows.System.Threading;

namespace ESP32AIControl.WP81.Core.State
{
    public sealed class DeviceRepository
    {
        private readonly Dictionary<string, WidgetState> _widgets =
            new Dictionary<string, WidgetState>();

        private readonly Dictionary<string, DateTimeOffset> _lastUpdates =
            new Dictionary<string, DateTimeOffset>();

        private readonly HashSet<string> _pendingOfflineDevices =
            new HashSet<string>(StringComparer.Ordinal);
        private ThreadPoolTimer _offlineTimer;
        private const int OfflineGracePeriodMs = 60000;

        // Raised once when the shared OFFLINE grace period expires.
        public event Action DevicesOfflineConfirmed;

        // IoTManager element IDs are globally unique across ESPs. The index
        // lets scenario code resolve "btn43" to the real widget/device without
        // putting a device ID into the exported scenario.
        private readonly Dictionary<string, string> _widgetIdIndex =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        public event EventHandler<WidgetState> WidgetChanged;
        public event EventHandler<WidgetState> WidgetAvailabilityChanged;

        /// <summary>
        /// Applies device-level MQTT reachability without clearing widget values
        /// or changing their last-measurement timestamps. A retained OFFLINE
        /// Last Will is provisional for 60 seconds; any fresh device packet
        /// cancels it immediately.
        /// </summary>
        public void SetDeviceAvailability(string deviceId, bool online)
        {
            if (string.IsNullOrWhiteSpace(deviceId))
                return;

            List<WidgetState> changed = null;
            lock (_widgets)
            {
                if (online)
                {
                    _pendingOfflineDevices.Remove(deviceId);
                    if (_pendingOfflineDevices.Count == 0 && _offlineTimer != null)
                    {
                        _offlineTimer.Cancel();
                        _offlineTimer = null;
                    }

                    foreach (var state in _widgets.Values)
                    {
                        if (!string.Equals(state.DeviceId, deviceId, StringComparison.Ordinal))
                            continue;
                        if (state.IsOnline) continue;
                        state.IsOnline = true;
                        if (changed == null) changed = new List<WidgetState>();
                        changed.Add(state.Clone());
                    }
                }
                else
                {
                    _pendingOfflineDevices.Add(deviceId);
                    if (_offlineTimer == null)
                    {
                        // One shared grace timer and one HELLO for a burst of
                        // offline Last Will packets, matching Android behavior.
                        _offlineTimer = ThreadPoolTimer.CreatePeriodicTimer(
                            ConfirmPendingDevicesOffline,
                            TimeSpan.FromMilliseconds(OfflineGracePeriodMs));
                    }
                }
            }

            RaiseAvailabilityChanges(changed);
        }

        private void ConfirmPendingDevicesOffline(ThreadPoolTimer timer)
        {
            List<WidgetState> changed = null;
            lock (_widgets)
            {
                if (_offlineTimer == null)
                    return;

                _offlineTimer.Cancel();
                _offlineTimer = null;

                var offlineIds = new HashSet<string>(_pendingOfflineDevices, StringComparer.Ordinal);
                _pendingOfflineDevices.Clear();
                foreach (var widget in _widgets.Values)
                {
                    if (!offlineIds.Contains(widget.DeviceId ?? string.Empty) || !widget.IsOnline)
                        continue;
                    widget.IsOnline = false;
                    if (changed == null) changed = new List<WidgetState>();
                    changed.Add(widget.Clone());
                }
            }

            RaiseAvailabilityChanges(changed);
            var handler = DevicesOfflineConfirmed;
            if (handler != null) handler();
        }

        private void RaiseAvailabilityChanges(IList<WidgetState> changed)
        {
            if (changed == null) return;
            var handler = WidgetAvailabilityChanged;
            if (handler == null) return;
            foreach (var widget in changed)
                handler(this, widget);
        }

        private void RaiseWidgetChanges(IList<WidgetState> changed)
        {
            if (changed == null) return;
            var handler = WidgetChanged;
            if (handler == null) return;
            foreach (var widget in changed)
                handler(this, widget);
        }

        public IEnumerable<WidgetState> Widgets
        {
            get { return _widgets.Values; }
        }

        public WidgetState Get(string deviceId, string widgetId)
        {
            var key = (deviceId ?? string.Empty) + "/" + (widgetId ?? string.Empty);

            lock (_widgets)
            {
                WidgetState state;
                if (_widgets.TryGetValue(key, out state))
                    return state.Clone();
            }

            return null;
        }

        public WidgetState GetByWidgetId(string widgetId)
        {
            if (string.IsNullOrWhiteSpace(widgetId))
                return null;

            lock (_widgets)
            {
                string key;
                if (!_widgetIdIndex.TryGetValue(widgetId, out key) || string.IsNullOrEmpty(key))
                    return null;

                WidgetState state;
                if (_widgets.TryGetValue(key, out state))
                    return state.Clone();
            }

            return null;
        }

        public IList<WidgetState> GetWidgetsById(string widgetId)
        {
            var result = new List<WidgetState>();
            if (string.IsNullOrWhiteSpace(widgetId))
                return result;

            lock (_widgets)
            {
                foreach (var state in _widgets.Values)
                {
                    if (string.Equals(state.Id, widgetId, StringComparison.OrdinalIgnoreCase))
                        result.Add(state.Clone());
                }
            }

            return result;
        }

        public IList<WidgetState> GetWidgetsSnapshot()
        {
            var result = new List<WidgetState>();

            lock (_widgets)
            {
                foreach (var state in _widgets.Values)
                    result.Add(state.Clone());
            }

            return result;
        }

        // Removes only the local cached widget record. No MQTT/ESP32 command is sent.
        // A later CONFIG/STATE message recreates the record through Apply().
        public bool RemoveLocal(string deviceId, string widgetId)
        {
            var key = (deviceId ?? string.Empty) + "/" + (widgetId ?? string.Empty);
            lock (_widgets)
            {
                if (!_widgets.Remove(key)) return false;
                var stampPrefix = key + "|";
                var oldStamps = new List<string>();
                foreach (var stamp in _lastUpdates.Keys)
                    if (stamp.StartsWith(stampPrefix, StringComparison.Ordinal)) oldStamps.Add(stamp);
                foreach (var stamp in oldStamps) _lastUpdates.Remove(stamp);

                if (!string.IsNullOrWhiteSpace(widgetId))
                {
                    var replacement = string.Empty;
                    foreach (var pair in _widgets)
                    {
                        if (string.Equals(pair.Value.Id, widgetId, StringComparison.OrdinalIgnoreCase))
                        {
                            if (replacement.Length > 0) { replacement = string.Empty; break; }
                            replacement = pair.Key;
                        }
                    }
                    if (replacement.Length == 0) _widgetIdIndex.Remove(widgetId);
                    else _widgetIdIndex[widgetId] = replacement;
                }
            }
            return true;
        }

        public bool Apply(Esp32Message message)
        {
            if (message == null || string.IsNullOrEmpty(message.WidgetId))
                return false;

            // Only CONFIG registers a widget. STATUS/EVENT messages for an
            // unknown widget are ignored instead of creating orphan records.
            if (message.Kind != Esp32MessageKind.Config &&
                message.Kind != Esp32MessageKind.Status &&
                message.Kind != Esp32MessageKind.Event)
                return false;

            var key = (message.DeviceId ?? string.Empty) + "/" + message.WidgetId;
            WidgetState state;

            lock (_widgets)
            {
                if (!_widgets.TryGetValue(key, out state))
                {
                    if (message.Kind != Esp32MessageKind.Config)
                        return false;

                    state = new WidgetState
                    {
                        DeviceId = message.DeviceId,
                        Id = message.WidgetId,
                        Description = message.Description,
                        WidgetType = message.WidgetType,
                        DefinitionName = string.IsNullOrEmpty(message.DefinitionName) ? message.WidgetType : message.DefinitionName,
                        ConfigJson = message.Kind == Esp32MessageKind.Config ? message.RawPayload : "{}",
                        Unit = message.Unit,
                        Topic = message.ConfigTopic,
                        Page = message.Page,
                        Order = message.Order
                    };
                    _widgets[key] = state;
                }

                UpdateWidgetIdIndex(state.Id, key);

                if (!string.IsNullOrEmpty(message.DeviceId))
                    state.DeviceId = message.DeviceId;
                if (!string.IsNullOrEmpty(message.Description))
                    state.Description = message.Description;
                if (!string.IsNullOrEmpty(message.WidgetType))
                {
                    state.WidgetType = message.WidgetType;
                    state.DefinitionName = string.IsNullOrEmpty(message.DefinitionName) ? message.WidgetType : message.DefinitionName;
                }
                if (!string.IsNullOrEmpty(message.Unit)) state.Unit = message.Unit;
                if (!string.IsNullOrEmpty(message.ConfigTopic)) state.Topic = message.ConfigTopic;
                if (message.Kind == Esp32MessageKind.Config && !string.IsNullOrWhiteSpace(message.RawPayload))
                    state.ConfigJson = message.RawPayload;
                if (!string.IsNullOrEmpty(message.Page))
                    state.Page = message.Page;
                if (message.Order != 0)
                    state.Order = message.Order;

                if (message.Kind == Esp32MessageKind.Status ||
                    message.Kind == Esp32MessageKind.Event)
                {
                    if (IsDuplicate(key, message.Value))
                        return false;

                    var isChart = (state.DefinitionName ?? string.Empty).StartsWith("chart", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(GetConfigString(state.ConfigJson, "widget"), "chart", StringComparison.OrdinalIgnoreCase);
                    state.Value = isChart && !string.IsNullOrWhiteSpace(message.RawPayload)
                        ? message.RawPayload
                        : message.Value;
                    state.UpdatedAt = DateTimeOffset.Now;
                }
            }

            var handler = WidgetChanged;
            if (handler != null)
                handler(this, state.Clone());
            return true;
        }

        private static string GetConfigString(string json, string key)
        {
            try
            {
                Windows.Data.Json.JsonObject root;
                Windows.Data.Json.IJsonValue value;
                if (Windows.Data.Json.JsonObject.TryParse(json ?? "{}", out root) &&
                    root.TryGetValue(key, out value) &&
                    value.ValueType == Windows.Data.Json.JsonValueType.String)
                    return value.GetString();
            }
            catch { }
            return string.Empty;
        }

        private void UpdateWidgetIdIndex(string widgetId, string key)
        {
            if (string.IsNullOrWhiteSpace(widgetId))
                return;

            string existing;
            if (!_widgetIdIndex.TryGetValue(widgetId, out existing))
            {
                _widgetIdIndex[widgetId] = key;
                return;
            }

            if (string.Equals(existing, key, StringComparison.OrdinalIgnoreCase))
                return;

            // Same element ID appeared on two devices. Treat it as ambiguous
            // instead of silently selecting the wrong ESP.
            _widgetIdIndex[widgetId] = string.Empty;
        }

        private bool IsDuplicate(string key, string value)
        {
            var stampKey = key + "|" + (value ?? string.Empty);
            DateTimeOffset previous;

            if (_lastUpdates.TryGetValue(stampKey, out previous))
            {
                if ((DateTimeOffset.Now - previous).TotalMilliseconds < 750)
                    return true;
            }

            _lastUpdates[stampKey] = DateTimeOffset.Now;
            return false;
        }
    }
}

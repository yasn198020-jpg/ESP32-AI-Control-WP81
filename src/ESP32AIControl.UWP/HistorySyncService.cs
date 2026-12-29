using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Windows.Storage;

namespace ESP32AIControl.UWP
{
    // Protocol v1 implementation shared with Android. History remains local; MQTT only transports missing points.
    public sealed class HistorySyncService : IDisposable
    {
        private const int ProtocolVersion = 1;
        private const int CatalogPageSize = 48, CatalogMaxPages = 256;
        private const int ChunkPoints = 24, MaxChunks = 4096, MaxPoints = ChunkPoints * MaxChunks;
        private const int MaxRawLength = 256, MaxActiveChannels = 3, MaxRetries = 6;
        private const long PeerTtlMs = 180000, RetryMs = 5000, CatalogCacheMs = 300000;
        private const long RestoreQuietMs = 15000, RestoreMaxWaitMs = 60000;
        private const long MaxRequestRangeMs = 48L * 60L * 60L * 1000L;
        private readonly MqttDeviceService _mqtt;
        private readonly HistoryStore _history;
        private readonly string _installationId;
        private readonly object _gate = new object();
        private readonly Dictionary<string, Peer> _peers = new Dictionary<string, Peer>(StringComparer.Ordinal);
        private readonly Dictionary<string, CatalogAssembly> _assemblies = new Dictionary<string, CatalogAssembly>(StringComparer.Ordinal);
        private readonly Dictionary<string, Incoming> _incoming = new Dictionary<string, Incoming>(StringComparer.Ordinal);
        private readonly Dictionary<string, Outgoing> _outgoing = new Dictionary<string, Outgoing>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _preparingOutgoing = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _completedArchives = new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly Dictionary<string, long> _catalogSentAt = new Dictionary<string, long>(StringComparer.Ordinal);
        private readonly Dictionary<string, PendingQuery> _pendingQueries = new Dictionary<string, PendingQuery>(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _pendingQueryKeys = new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly HashSet<string> _catalogSending = new HashSet<string>(StringComparer.Ordinal);
        private readonly object _restoreBatchGate = new object();
        private readonly List<HistoryPoint> _restoreBatchPoints = new List<HistoryPoint>();
        private readonly List<string> _restoreBatchStagingKeys = new List<string>();
        private long _restoreBatchStartedAt, _restoreBatchLastAt;
        private CancellationTokenSource _lifetime;
        private bool _restoreQueueRunning;
        private readonly Queue<QueuedRange> _restoreQueue = new Queue<QueuedRange>();
        private readonly HashSet<string> _restoreQueuedKeys = new HashSet<string>(StringComparer.Ordinal);
        private bool _profileReady;
        private string _profileId = "";
        private bool _disposed;
        private IList<HistoryAvailabilityRange> _localCatalog;
        private long _localCatalogAt;

        private sealed class Peer
        {
            public string Id;
            public long LastSeen;
            public IList<HistoryAvailabilityRange> Catalog = new List<HistoryAvailabilityRange>();
            public long CatalogVersion;
            public bool Truncated;
        }
        private sealed class CatalogAssembly
        {
            public long Version;
            public int PageCount, TotalRanges;
            public bool Truncated;
            public readonly Dictionary<int, IList<HistoryAvailabilityRange>> Pages = new Dictionary<int, IList<HistoryAvailabilityRange>>();
        }
        private sealed class Incoming
        {
            public string Profile, Peer, RequestId, Device, Widget, ArchiveKey, StagingKey;
            public long Since, Until;
            public int SourceCount;
            public string SourceFingerprint, FailureReason;
            public int ChunkCount, TotalPoints;
            public readonly Dictionary<int, string> Hashes = new Dictionary<int, string>();
            public readonly Dictionary<int, int> PointCounts = new Dictionary<int, int>();
            public int Imported, Duplicates, RequestAttempts;
            public bool PeriodBroadcast;
            public DateTime StartedAt = DateTime.UtcNow;
            public readonly TaskCompletionSource<bool> Completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly SemaphoreSlim ImportGate = new SemaphoreSlim(1, 1);
        }
        private sealed class Outgoing
        {
            public string Profile, Peer, RequestId, Device, Widget;
            public long Since, Until;
            public IList<HistoryPoint> Points;
            public int ChunkCount, TotalPoints;
            public readonly HashSet<int> Acked = new HashSet<int>();
            public readonly Dictionary<int, TaskCompletionSource<bool>> ChunkAcks = new Dictionary<int, TaskCompletionSource<bool>>();
            public TaskCompletionSource<bool> CompleteAck = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            public readonly object Sync = new object();
        }
        private sealed class QueryOffer
        {
            public string Peer, Fingerprint, Reason;
            public int PointCount;
            public long Since, Until;
            public bool Available = true;
        }
        private sealed class PendingQuery
        {
            public string Id, Key, FallbackPeer, Device, Widget, Fingerprint;
            public long Since, Until;
            public int SourceCount;
            public bool Truncated;
            public readonly Dictionary<string, QueryOffer> Offers = new Dictionary<string, QueryOffer>(StringComparer.Ordinal);
        }
        private sealed class QueuedRange
        {
            public string Profile, Peer, Key;
            public HistoryAvailabilityRange Range;
            public int Attempts;
            public long NotBefore;
            public long RetryDelayMs = 15000;
        }

        public event Action<string> Diagnostic;
        public string InstallationId { get { return _installationId; } }

        public HistorySyncService(MqttDeviceService mqtt, HistoryStore history)
        {
            _mqtt = mqtt ?? throw new ArgumentNullException("mqtt");
            _history = history ?? throw new ArgumentNullException("history");
            object saved;
            string id = "";
            try
            {
                if (ApplicationData.Current.LocalSettings.Values.TryGetValue("history_sync_installation_id_v1", out saved))
                    id = Convert.ToString(saved) ?? "";
            }
            catch { }
            Guid parsed;
            if (!Guid.TryParse(id, out parsed))
            {
                id = Guid.NewGuid().ToString("D").ToLowerInvariant();
                ApplicationData.Current.LocalSettings.Values["history_sync_installation_id_v1"] = id;
            }
            _installationId = id.ToLowerInvariant();
            LoadCompletedArchives();
            _mqtt.HistorySyncMessage += OnMqttMessage;
        }

        private void Log(string value) { try { Diagnostic?.Invoke("HISTORY_SYNC " + value); } catch { } }
        private static string Key(string profile, string peer) { return (profile ?? "") + "\0" + (peer ?? ""); }
        private static string ProfileDeviceKey(string profile, string rawDeviceId)
        {
            return String.IsNullOrWhiteSpace(profile) ? (rawDeviceId ?? "") : profile + "::" + (rawDeviceId ?? "");
        }
        private static string TransferKey(string profile, string peer, string request) { return (profile ?? "") + "\0" + (peer ?? "") + "\0" + (request ?? ""); }
        // Incoming and outgoing work share one bidirectional slot for each peer.
        private HashSet<string> ActiveChannelPeersLocked(string profile, string excludePreparingKey = null)
        {
            var peers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in _incoming.Values) if (item.Profile == profile) peers.Add(item.Peer);
            foreach (var item in _outgoing.Values) if (item.Profile == profile) peers.Add(item.Peer);
            string prefix = (profile ?? "") + "\0";
            foreach (var item in _preparingOutgoing)
                if (item.Key.StartsWith(prefix, StringComparison.Ordinal) && item.Key != excludePreparingKey)
                    peers.Add(item.Value);
            return peers;
        }
        private bool IsPeerChannelBusyLocked(string profile, string peer, string excludePreparingKey = null)
        {
            return ActiveChannelPeersLocked(profile, excludePreparingKey).Contains(peer);
        }
        private JObject Envelope()
        {
            return new JObject { ["protocolVersion"] = ProtocolVersion, ["installationId"] = _installationId,
                ["sentAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        }
        private Task<bool> SendAsync(string type, JObject payload)
        {
            payload["protocolVersion"] = ProtocolVersion;
            payload["installationId"] = _installationId;
            payload["sentAt"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            string target = (string)payload["targetInstallationId"] ?? "broadcast";
            string request = (string)payload["requestId"] ?? (string)payload["queryId"] ?? "";
            string index = payload["chunkIndex"] == null ? "-" : Convert.ToString(payload["chunkIndex"]);
            Log("TX type=" + type + " from=" + _installationId + " to=" + target +
                " request=" + request + " index=" + index + QueryLogDetails(payload));
            return _mqtt.PublishHistorySyncMessageAsync(_installationId, type, payload.ToString(Formatting.None));
        }
        private static string QueryLogDetails(JObject payload)
        {
            if (payload == null) return "";
            string device = (string)payload["deviceId"] ?? "";
            string widget = (string)payload["widgetId"] ?? "";
            long since = (long?)payload["since"] ?? 0;
            long until = (long?)payload["until"] ?? 0;
            if ((string)payload["queryId"] == null)
                return device.Length == 0 && widget.Length == 0 ? "" :
                    " series=" + device + "/" + widget +
                    " range=" + since.ToString(CultureInfo.InvariantCulture) +
                    ".." + until.ToString(CultureInfo.InvariantCulture);
            int points = (int?)payload["sourcePointCount"] ?? 0;
            string fingerprint = (string)payload["sourceFingerprint"] ?? "";
            if (fingerprint.Length > 12) fingerprint = fingerprint.Substring(0, 12);
            return " query=" + ((string)payload["queryId"] ?? "") +
                " series=" + device + "/" + widget +
                " since=" + since.ToString(CultureInfo.InvariantCulture) +
                " until=" + until.ToString(CultureInfo.InvariantCulture) +
                " points=" + points + (fingerprint.Length == 0 ? "" : " fingerprint=" + fingerprint);
        }
        private static bool ValidUuid(string value) { Guid g; return Guid.TryParse(value, out g) && g.ToString("D").Equals(value, StringComparison.OrdinalIgnoreCase); }
        private static bool IntervalsOverlap(long requestedSince, long requestedUntil, long offeredSince, long offeredUntil)
        {
            return requestedSince > 0 && requestedUntil >= requestedSince && offeredSince > 0 &&
                offeredUntil >= offeredSince && offeredSince <= requestedUntil && offeredUntil >= requestedSince;
        }
        private static bool ValidHash(string value) { return !String.IsNullOrEmpty(value) && value.Length == 64 && value.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')); }

        public void OnConnected(string profileId, IList<DeviceModel> devices)
        {
            if (_disposed) return;
            if (_lifetime != null) { _lifetime.Cancel(); _lifetime.Dispose(); }
            _profileId = profileId ?? "";
            _lifetime = new CancellationTokenSource();
            lock (_gate) { _profileReady = false; _localCatalog = null; _localCatalogAt = 0; }
            Log("identity platform=Windows installation=" + _installationId);
            Log("connected profile=" + _profileId + " installation=" + _installationId);
            _ = PrepareProfileAsync(_profileId, devices, _lifetime.Token);
        }
        // Inventory changes never initiate History Sync. Only an explicit user command may restore.
        public void OnInventoryChanged(IList<DeviceModel> devices) { }
        public async Task<bool> RequestManualRestoreAsync()
        {
            if (_disposed || !_profileReady || !_mqtt.IsConnected || String.IsNullOrEmpty(_profileId))
            {
                Log("manual restore rejected: MQTT profile is not ready");
                return false;
            }
            string profile = _profileId;
            var configs = _history.GraphConfigs()
                .Where(x => x != null && !String.IsNullOrWhiteSpace(x.DeviceId) &&
                    !String.IsNullOrWhiteSpace(x.WidgetId))
                .ToList();
            if (configs.Count == 0)
            {
                Log("manual restore has no configured graph series");
                return false;
            }

            var periods = new List<Tuple<string, string, long, long>>();
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long retentionDays = _history.RetentionDays > 0 ? _history.RetentionDays : 30;
            long retentionSince = now - Math.Max(1L, retentionDays) * 86400000L;
            foreach (var config in configs)
            {
                long cadence = Math.Max(1000L, config.IntervalMs);
                long tolerance = cadence / 5L;
                var points = await _history.LoadAsync(config.DeviceId, config.WidgetId, 0);
                points = points.OrderBy(x => x.Timestamp).ToList();
                if (points.Count == 0)
                {
                    periods.Add(Tuple.Create(config.DeviceId, config.WidgetId, retentionSince, now));
                    continue;
                }

                if (points[0].Timestamp > retentionSince)
                    periods.Add(Tuple.Create(config.DeviceId, config.WidgetId, retentionSince, points[0].Timestamp - 1L));
                for (int i = 1; i < points.Count; i++)
                {
                    long previous = points[i - 1].Timestamp;
                    long next = points[i].Timestamp;
                    if (next - previous > cadence + tolerance)
                        periods.Add(Tuple.Create(config.DeviceId, config.WidgetId, previous + 1L, next - 1L));
                }
                if (now - points[points.Count - 1].Timestamp > cadence + tolerance)
                    periods.Add(Tuple.Create(config.DeviceId, config.WidgetId, points[points.Count - 1].Timestamp + 1L, now));
            }

            var bounded = new List<Tuple<string, string, long, long>>();
            foreach (var period in periods.Where(x => x.Item3 > 0 && x.Item4 >= x.Item3))
            {
                long cursor = period.Item3;
                while (cursor <= period.Item4)
                {
                    long end = Math.Min(period.Item4, cursor + MaxRequestRangeMs);
                    bounded.Add(Tuple.Create(period.Item1, period.Item2, cursor, end));
                    if (end == period.Item4) break;
                    cursor = end + 1L;
                }
            }
            if (bounded.Count == 0)
            {
                Log("manual restore found no missing graph periods profile=" + profile);
                return false;
            }

            lock (_restoreBatchGate)
            {
                if (_restoreBatchStartedAt != 0)
                {
                    Log("manual restore already collecting profile=" + profile);
                    return false;
                }
                _restoreBatchPoints.Clear();
                _restoreBatchStagingKeys.Clear();
                _restoreBatchStartedAt = now;
                _restoreBatchLastAt = 0;
            }
            _ = FinalizeRestoreBatchAfterWindowAsync(profile);

            int published = 0;
            foreach (var period in bounded)
            {
                if (_disposed || !_mqtt.IsConnected || profile != _profileId) break;
                string rawDeviceId = period.Item1;
                string prefix = String.IsNullOrWhiteSpace(profile) ? "" : profile + "::";
                if (rawDeviceId.StartsWith(prefix, StringComparison.Ordinal))
                    rawDeviceId = rawDeviceId.Substring(prefix.Length);
                var request = Envelope();
                request["requestId"] = Guid.NewGuid().ToString("D").ToLowerInvariant();
                request["deviceId"] = rawDeviceId;
                request["widgetId"] = period.Item2;
                request["since"] = period.Item3;
                request["until"] = period.Item4;
                if (await SendAsync("period_request", request)) published++;
            }
            if (published == 0)
            {
                lock (_restoreBatchGate)
                {
                    _restoreBatchPoints.Clear();
                    _restoreBatchStagingKeys.Clear();
                    _restoreBatchStartedAt = 0;
                    _restoreBatchLastAt = 0;
                }
            }
            Log("manual restore period broadcast profile=" + profile + " periods=" + published +
                " peers=broadcast collectionWindowMs=" + RestoreMaxWaitMs);
            return published > 0;
        }

        public void OnDisconnected()
        {
            if (_lifetime != null) { _lifetime.Cancel(); _lifetime.Dispose(); _lifetime = null; }
            List<Incoming> interrupted;
            lock (_gate)
            {
                interrupted = _incoming.Values.ToList();
                _peers.Clear(); _assemblies.Clear(); _incoming.Clear(); _outgoing.Clear(); _preparingOutgoing.Clear();
                _catalogSentAt.Clear(); _catalogSending.Clear();
                _pendingQueries.Clear(); _pendingQueryKeys.Clear();
                _localCatalog = null; _localCatalogAt = 0;
                _profileReady = false;
            }
            foreach (var transfer in interrupted) transfer.Completion.TrySetResult(false);
            lock (_restoreBatchGate)
            {
                _restoreBatchPoints.Clear();
                _restoreBatchStagingKeys.Clear();
                _restoreBatchStartedAt = 0;
                _restoreBatchLastAt = 0;
            }
            _profileId = "";
            Log("disconnected; profile state cleared");
        }
        private async Task PrepareProfileAsync(string profileId, IList<DeviceModel> devices, CancellationToken token)
        {
            try
            {
                await _history.MigrateLegacyDeviceIdsAsync(profileId,
                    (devices ?? new List<DeviceModel>()).Where(device => device != null)
                        .Select(device => device.Id).ToList());
                if (token.IsCancellationRequested || _disposed) return;
                lock (_gate) _profileReady = true;
            }
            catch (Exception ex) { Log("profile initialization failed: " + ex.Message); }
        }

        private void OnMqttMessage(string peerId, string type, string payload, bool retained)
        {
            if (_disposed || !_profileReady || retained || peerId == _installationId) return;
            JObject msg;
            try { msg = JObject.Parse(payload); }
            catch
            {
                Log("RX rejected type=" + type + " from=" + peerId + " reason=invalid_json");
                return;
            }
            int? protocolVersion = (int?)msg["protocolVersion"];
            string payloadInstallationId = (string)msg["installationId"];
            if (protocolVersion != ProtocolVersion)
            {
                Log("RX rejected type=" + type + " from=" + peerId +
                    " reason=protocol_version payload=" + (protocolVersion.HasValue ? protocolVersion.Value.ToString() : "missing"));
                return;
            }
            if (!String.Equals(payloadInstallationId, peerId, StringComparison.OrdinalIgnoreCase))
            {
                Log("RX rejected type=" + type + " from=" + peerId +
                    " reason=installation_id payload=" + (payloadInstallationId ?? "missing"));
                return;
            }
            if (type != "hello" && type != "announce" && type != "catalog" &&
                type != "query" && type != "period_request" && type != "offer" && type != "request" && type != "chunk" &&
                type != "ack" && type != "complete" && type != "cancel")
            {
                Log("RX rejected type=" + type + " from=" + peerId + " reason=unknown_type");
                return;
            }
            string target = (string)msg["targetInstallationId"] ?? "broadcast";
            string request = (string)msg["requestId"] ?? (string)msg["queryId"] ?? "";
            string index = msg["chunkIndex"] == null ? "-" : Convert.ToString(msg["chunkIndex"]);
            Log("RX type=" + type + " from=" + peerId + " to=" + target +
                " request=" + request + " index=" + index + QueryLogDetails(msg));
            lock (_gate)
            {
                Peer existing;
                if (!_peers.TryGetValue(Key(_profileId, peerId), out existing))
                    _peers[Key(_profileId, peerId)] = existing = new Peer { Id = peerId };
                existing.LastSeen = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            switch (type)
            {
                case "hello":
                    Log("legacy History Sync hello ignored; manual catalogRequest required peer=" + peerId);
                    break;
                case "announce":
                    bool catalogRequested = (bool?)msg["catalogRequest"] ?? false;
                    Log("peer discovered " + peerId + " catalogRequested=" + catalogRequested);
                    // A manual graph restore explicitly requests a fresh catalog.
                    // Bypass both the per-peer publish throttle and the local catalog cache,
                    // otherwise a recent catalog can suppress the only response to this request.
                    if (catalogRequested) _ = SendCatalogAsync(peerId, force: true);
                    break;
                case "catalog":
                    ReceiveCatalog(peerId, msg);
                    break;
                case "query":
                    _ = HandleQueryAsync(peerId, msg);
                    break;
                case "period_request":
                    _ = HandlePeriodRequestAsync(peerId, msg);
                    break;
                case "offer":
                    HandleOffer(peerId, msg);
                    break;
                case "request":
                    _ = HandleRequestAsync(peerId, msg);
                    break;
                case "chunk":
                    _ = HandleChunkAsync(peerId, msg);
                    break;
                case "ack":
                    HandleAck(peerId, msg);
                    break;
                case "complete":
                    _ = HandleCompleteAsync(peerId, msg);
                    break;
                case "cancel":
                    HandleCancel(peerId, msg);
                    break;
            }
            // Restore planning is started only by RequestManualRestoreAsync; inbound packets only serve that session or answer peers.
            // Running it for every chunk/ACK caused a request storm.
        }

        private async Task<IList<HistoryAvailabilityRange>> LocalCatalogAsync(bool force = false)
        {
            if (!force && _localCatalog != null && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - _localCatalogAt < CatalogCacheMs)
                return _localCatalog;
            var allRanges = await _history.AvailabilityCatalogAsync();
            string prefix = String.IsNullOrWhiteSpace(_profileId) ? "" : _profileId + "::";
            _localCatalog = allRanges.Where(range => prefix.Length == 0
                    ? range.DeviceId.IndexOf("::", StringComparison.Ordinal) < 0
                    : range.DeviceId.StartsWith(prefix, StringComparison.Ordinal))
                .Select(range => new HistoryAvailabilityRange {
                    DeviceId = prefix.Length == 0 ? range.DeviceId : range.DeviceId.Substring(prefix.Length),
                    WidgetId = range.WidgetId, Since = range.Since, Until = range.Until,
                    PointCount = range.PointCount, Fingerprint = range.Fingerprint
                }).ToList();
            _localCatalogAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            return _localCatalog;
        }
        private async Task SendCatalogAsync(string peerId, bool force = false)
        {
            string key = Key(_profileId, peerId);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            lock (_gate)
            {
                long last;
                if (!force && _catalogSentAt.TryGetValue(key, out last) && now - last < CatalogCacheMs) return;
                // hello, announce and inventory updates can overlap while catalog
                // pages are being prepared. Only one publisher per peer is allowed.
                if (!_catalogSending.Add(key)) return;
            }
            try
            {
                var ranges = await LocalCatalogAsync(force);
                int pages = Math.Max(1, Math.Min(CatalogMaxPages, (ranges.Count + CatalogPageSize - 1) / CatalogPageSize));
                for (int page = 0; page < pages; page++)
                {
                    var array = new JArray();
                    foreach (var item in ranges.Skip(page * CatalogPageSize).Take(CatalogPageSize))
                        array.Add(new JObject { ["d"] = item.DeviceId, ["w"] = item.WidgetId, ["s"] = item.Since,
                            ["e"] = item.Until, ["n"] = item.PointCount, ["h"] = item.Fingerprint });
                    var message = Envelope();
                    message["catalogVersion"] = now; message["pageIndex"] = page; message["pageCount"] = pages;
                    message["totalRanges"] = ranges.Count; message["truncated"] = ranges.Count > CatalogPageSize * CatalogMaxPages;
                    message["ranges"] = array;
                    if (!await SendAsync("catalog", message)) { Log("catalog publish failed peer=" + peerId + " page=" + page); return; }
                }
                lock (_gate) _catalogSentAt[key] = now;
                Log("catalog sent peer=" + peerId + " ranges=" + ranges.Count + " pages=" + pages);
            }
            finally
            {
                lock (_gate) _catalogSending.Remove(key);
            }
        }
        private async Task SendCatalogToPeersAsync(string profile)
        {
            List<string> peers;
            lock (_gate) peers = _peers.Values.Where(p => p.LastSeen + PeerTtlMs > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Select(p => p.Id).Distinct().ToList();
            foreach (string peer in peers) await SendCatalogAsync(peer);
        }
        private void ReceiveCatalog(string peerId, JObject msg)
        {
            long version = (long?)msg["catalogVersion"] ?? 0;
            int index = (int?)msg["pageIndex"] ?? -1, count = (int?)msg["pageCount"] ?? 0;
            int total = (int?)msg["totalRanges"] ?? -1;
            bool truncated = (bool?)msg["truncated"] ?? false;
            var array = msg["ranges"] as JArray;
            if (version <= 0 || count < 1 || count > CatalogMaxPages || index < 0 || index >= count ||
                total < 0 || total > CatalogPageSize * CatalogMaxPages * 100 || array == null || array.Count > CatalogPageSize ||
                truncated != (total > CatalogPageSize * CatalogMaxPages)) return;
            var ranges = new List<HistoryAvailabilityRange>();
            foreach (JObject item in array.OfType<JObject>())
            {
                string d = (string)item["d"] ?? "", w = (string)item["w"] ?? "", hash = (string)item["h"] ?? "";
                long s = (long?)item["s"] ?? 0, e = (long?)item["e"] ?? 0;
                int n = (int?)item["n"] ?? 0;
                if (d.Length == 0 || w.Length == 0 || s <= 0 || e < s || n <= 0 || (hash.Length > 0 && !ValidHash(hash))) return;
                ranges.Add(new HistoryAvailabilityRange { DeviceId=d, WidgetId=w, Since=s, Until=e, PointCount=n, Fingerprint=hash });
            }
            string key = Key(_profileId, peerId);
            IList<HistoryAvailabilityRange> ready = null;
            lock (_gate)
            {
                CatalogAssembly assembly;
                if (!_assemblies.TryGetValue(key, out assembly) || assembly.Version != version ||
                    assembly.PageCount != count || assembly.TotalRanges != total || assembly.Truncated != truncated)
                    _assemblies[key] = assembly = new CatalogAssembly { Version=version, PageCount=count, TotalRanges=total, Truncated=truncated };
                assembly.Pages[index] = ranges;
                if (assembly.Pages.Count == count)
                {
                    ready = Enumerable.Range(0,count).SelectMany(i => assembly.Pages[i]).Take(CatalogPageSize * CatalogMaxPages).ToList();
                    _assemblies.Remove(key);
                }
            }
            if (ready == null || (!truncated && ready.Count != total) ||
                (truncated && ready.Count != CatalogPageSize * CatalogMaxPages)) return;
            lock (_gate)
            {
                Peer peer; if (!_peers.TryGetValue(key, out peer)) _peers[key] = peer = new Peer { Id=peerId };
                peer.Catalog = ready; peer.CatalogVersion = version; peer.Truncated = truncated; peer.LastSeen = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            }
            Log("catalog received peer=" + peerId + " ranges=" + ready.Count);
            WakeRestoreQueueForCatalog(ready);
            _ = PumpRestoreQueueAsync();
        }

        private void WakeRestoreQueueForCatalog(IList<HistoryAvailabilityRange> catalog)
        {
            int awakened = 0;
            lock (_gate)
            {
                foreach (var queued in _restoreQueue)
                {
                    if (queued.Profile != _profileId) continue;
                    bool advertised = catalog.Any(range =>
                        range.DeviceId == queued.Range.DeviceId &&
                        range.WidgetId == queued.Range.WidgetId &&
                        range.Since <= queued.Range.Until &&
                        range.Until >= queued.Range.Since);
                    if (advertised && queued.NotBefore > 0)
                    {
                        queued.NotBefore = 0;
                        awakened++;
                    }
                }
            }
            if (awakened > 0)
                Log("queue awakened by catalog peerRanges=" + catalog.Count + " items=" + awakened);
        }

        private async Task PlanAsync()
        {
            if (!_mqtt.IsConnected || String.IsNullOrEmpty(_profileId)) return;
            var local = await LocalCatalogAsync(true);
            List<Peer> peers;
            lock (_gate) peers = _peers.Values.Where(p => p.LastSeen + PeerTtlMs > DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() && p.CatalogVersion > 0).ToList();
            if (peers.Count == 0) return;
            var localGroups = local.GroupBy(x => x.DeviceId + "\u001f" + x.WidgetId).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
            var candidates = new List<Tuple<string,HistoryAvailabilityRange>>();
            foreach (var peer in peers)
                foreach (var range in peer.Catalog)
                    candidates.Add(Tuple.Create(peer.Id, range));
            var selected = candidates.GroupBy(x => x.Item1 + "\u001f" + x.Item2.DeviceId + "\u001f" + x.Item2.WidgetId + "\u001f" +
                x.Item2.Since.ToString(CultureInfo.InvariantCulture) + "\u001f" + x.Item2.Until.ToString(CultureInfo.InvariantCulture) + "\u001f" + x.Item2.Fingerprint)
                .Select(g => g.OrderByDescending(x => x.Item2.PointCount).First()).ToList();
            var queued = new List<QueuedRange>();
            foreach (var candidate in selected)
            {
                var range = candidate.Item2;
                string series = range.DeviceId + "\u001f" + range.WidgetId;
                List<HistoryAvailabilityRange> localSeries;
                if (localGroups.TryGetValue(series, out localSeries) &&
                    localSeries.Any(x => x.Since == range.Since && x.Until == range.Until &&
                        String.Equals(x.Fingerprint, range.Fingerprint, StringComparison.Ordinal))) continue;
                string archiveKey = ArchiveKey(_profileId, candidate.Item1, range);
                lock (_gate) if (_completedArchives.ContainsKey(archiveKey)) continue;
                if (range.Until - range.Since > MaxRequestRangeMs) continue;
                string queueKey = RestoreQueueKey(_profileId, candidate.Item1, range);
                queued.Add(new QueuedRange { Profile = _profileId, Peer = candidate.Item1, Range = range, Key = queueKey });
            }
            EnqueueRestoreRanges(queued);
        }

        private static string QueryKey(string profile, string device, string widget, long since, long until, string fingerprint)
        {
            return String.Join("\0", new[] { profile ?? "", device ?? "", widget ?? "",
                since.ToString(CultureInfo.InvariantCulture), until.ToString(CultureInfo.InvariantCulture), fingerprint ?? "" });
        }
        private static string RestoreQueueKey(string profile, string peer, HistoryAvailabilityRange range)
        {
            return String.Join("\0", new[] { profile ?? "", peer ?? "", range.DeviceId ?? "", range.WidgetId ?? "",
                range.Since.ToString(CultureInfo.InvariantCulture), range.Until.ToString(CultureInfo.InvariantCulture), range.Fingerprint ?? "" });
        }
        private void EnqueueRestoreRanges(IEnumerable<QueuedRange> ranges)
        {
            int added = 0;
            int pending;
            lock (_gate)
            {
                foreach (var item in ranges)
                {
                    if (_restoreQueuedKeys.Add(item.Key))
                    {
                        _restoreQueue.Enqueue(item);
                        added++;
                    }
                }
                pending = _restoreQueue.Count;
            }
            if (added > 0) Log("queue enqueue added=" + added + " pending=" + pending);
            _ = PumpRestoreQueueAsync();
        }

        private async Task PumpRestoreQueueAsync()
        {
            lock (_gate)
            {
                if (_restoreQueueRunning || _disposed || !_mqtt.IsConnected) return;
                _restoreQueueRunning = true;
            }
            try
            {
                while (!_disposed && _mqtt.IsConnected && !String.IsNullOrEmpty(_profileId))
                {
                    QueuedRange item = null;
                    long waitMs = 0;
                    lock (_gate)
                    {
                        int count = _restoreQueue.Count;
                        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        for (int i = 0; i < count; i++)
                        {
                            var candidate = _restoreQueue.Dequeue();
                            if (item == null && candidate.Profile == _profileId && candidate.NotBefore <= now) item = candidate;
                            else
                            {
                                _restoreQueue.Enqueue(candidate);
                                long delay = candidate.Profile == _profileId
                                    ? Math.Max(1, candidate.NotBefore - now)
                                    : RetryMs;
                                if (waitMs == 0 || delay < waitMs) waitMs = delay;
                            }
                        }
                    }
                    if (item == null)
                    {
                        if (waitMs > 0) _ = Task.Delay((int)Math.Min(Int32.MaxValue, waitMs)).ContinueWith(_ => PumpRestoreQueueAsync());
                        break;
                    }

                    bool completed = false;
                    try { completed = await StartQueryAsync(item); }
                    catch (Exception ex) { Log("queue dispatch failed: " + ex.Message); }
                    lock (_gate)
                    {
                        if (completed)
                        {
                            _restoreQueuedKeys.Remove(item.Key);
                            Log("queue completed series=" + item.Range.DeviceId + "/" + item.Range.WidgetId);
                        }
                        else
                        {
                            item.Attempts++;
                            item.NotBefore = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + item.RetryDelayMs;
                            _restoreQueue.Enqueue(item);
                            Log("queue deferred series=" + item.Range.DeviceId + "/" + item.Range.WidgetId +
                                " attempts=" + item.Attempts + " pending=" + _restoreQueue.Count);
                        }
                    }
                }
            }
            finally
            {
                long waitMs = 0;
                lock (_gate)
                {
                    _restoreQueueRunning = false;
                    var currentProfileItems = _restoreQueue.Where(x => x.Profile == _profileId).ToList();
                    if (currentProfileItems.Count > 0)
                    {
                        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        waitMs = Math.Max(1, currentProfileItems.Min(x => x.NotBefore) - now);
                    }
                }
                if (waitMs > 0 && !_disposed && _mqtt.IsConnected)
                    _ = Task.Delay((int)Math.Min(Int32.MaxValue, waitMs)).ContinueWith(_ => PumpRestoreQueueAsync());
            }
        }

        private async Task<bool> StartQueryAsync(QueuedRange item)
        {
            item.RetryDelayMs = 15000;
            string completedArchiveKey = ArchiveKey(_profileId, item.Peer, item.Range);
            lock (_gate) if (_completedArchives.ContainsKey(completedArchiveKey)) return true;
            string fallbackPeer = item.Peer;
            HistoryAvailabilityRange range = item.Range;
            string key = QueryKey(_profileId, range.DeviceId, range.WidgetId, range.Since, range.Until, range.Fingerprint);
            var pending = new PendingQuery {
                Id = Guid.NewGuid().ToString("D").ToLowerInvariant(), Key = key,
                FallbackPeer = fallbackPeer, Device = range.DeviceId, Widget = range.WidgetId,
                Since = range.Since, Until = range.Until, SourceCount = range.PointCount,
                Fingerprint = range.Fingerprint ?? "", Truncated = false
            };
            lock (_gate)
            {
                if (ActiveChannelPeersLocked(_profileId).Count >= MaxActiveChannels ||
                    _pendingQueries.Count >= MaxActiveChannels || _pendingQueryKeys.ContainsKey(key)) return false;
                _pendingQueries[pending.Id] = pending;
                _pendingQueryKeys[key] = pending.Id;
            }
            var msg = Envelope();
            msg["queryId"] = pending.Id; msg["deviceId"] = range.DeviceId; msg["widgetId"] = range.WidgetId;
            msg["since"] = range.Since; msg["until"] = range.Until;
            msg["sourcePointCount"] = range.PointCount; msg["sourceFingerprint"] = range.Fingerprint ?? "";
            bool querySent = false;
            try { querySent = await SendAsync("query", msg); }
            catch (Exception ex) { Log("query publish failed query=" + pending.Id + " error=" + ex.Message); }
            if (!querySent)
            {
                lock (_gate) { _pendingQueries.Remove(pending.Id); _pendingQueryKeys.Remove(key); }
                return false;
            }
            Log("query broadcast query=" + pending.Id + " series=" + range.DeviceId + "/" + range.WidgetId +
                " since=" + range.Since + " until=" + range.Until);
            return await CompleteQueryAfterWindowAsync(pending, item);
        }
        private async Task<bool> CompleteQueryAfterWindowAsync(PendingQuery pending, QueuedRange item)
        {
            await Task.Delay(1200);
            QueryOffer selected;
            string peer;
            List<QueuedRange> additional;
            lock (_gate)
            {
                PendingQuery current;
                if (!_pendingQueries.TryGetValue(pending.Id, out current) || !Object.ReferenceEquals(current, pending)) return false;
                _pendingQueries.Remove(pending.Id); _pendingQueryKeys.Remove(pending.Key);
                var availableOffers = pending.Offers.Values.Where(x => x.Available).Where(offer =>
                {
                    var candidateRange = new HistoryAvailabilityRange {
                        DeviceId = pending.Device, WidgetId = pending.Widget,
                        Since = pending.Since, Until = pending.Until,
                        PointCount = offer.PointCount, Fingerprint = offer.Fingerprint ?? ""
                    };
                    return !_completedArchives.ContainsKey(ArchiveKey(_profileId, offer.Peer, candidateRange));
                }).ToList();
                selected = availableOffers.FirstOrDefault(x => x.Peer == item.Peer) ??
                    availableOffers.OrderByDescending(x => x.PointCount)
                        .ThenBy(x => x.Peer, StringComparer.Ordinal).FirstOrDefault();
                bool busyResponses = pending.Offers.Values.Any(x =>
                    x.Reason == "peer_channel_busy" || x.Reason == "channel_limit");
                bool catalogSourceResponded = pending.Offers.ContainsKey(pending.FallbackPeer);
                if (selected == null && pending.Offers.Count > 0 &&
                    (busyResponses || catalogSourceResponded))
                {
                    item.RetryDelayMs = busyResponses ? 15000 : 300000;
                    Log("queue query unavailable series=" + pending.Device + "/" + pending.Widget +
                        " responses=" + pending.Offers.Count + " reason=" + (busyResponses ? "channels_busy" : "no_data"));
                    return false;
                }
                peer = selected == null ? pending.FallbackPeer : selected.Peer;
                additional = availableOffers.Where(x => x.Peer != peer).Where(offer =>
                {
                    var candidateRange = new HistoryAvailabilityRange {
                        DeviceId = pending.Device, WidgetId = pending.Widget,
                        Since = pending.Since, Until = pending.Until,
                        PointCount = offer.PointCount, Fingerprint = offer.Fingerprint ?? ""
                    };
                    return !_completedArchives.ContainsKey(ArchiveKey(_profileId, offer.Peer, candidateRange));
                }).Select(offer =>
                {
                    var offeredRange = new HistoryAvailabilityRange {
                        DeviceId = pending.Device, WidgetId = pending.Widget,
                        Since = pending.Since, Until = pending.Until,
                        PointCount = offer.PointCount, Fingerprint = offer.Fingerprint ?? ""
                    };
                    return new QueuedRange {
                        Profile = _profileId, Peer = offer.Peer, Range = offeredRange,
                        Key = RestoreQueueKey(_profileId, offer.Peer, offeredRange)
                    };
                }).ToList();
            }
            if (additional.Count > 0)
            {
                EnqueueRestoreRanges(additional);
                Log("query queued additional peers query=" + pending.Id + " peers=" + additional.Count);
            }
            var range = new HistoryAvailabilityRange {
                DeviceId = pending.Device, WidgetId = pending.Widget, Since = pending.Since, Until = pending.Until,
                PointCount = selected == null ? pending.SourceCount : selected.PointCount,
                Fingerprint = selected == null ? pending.Fingerprint : selected.Fingerprint
            };
            Log("query selected query=" + pending.Id + " offers=" + pending.Offers.Count +
                " peer=" + peer + " fallback=" + (selected == null));
            return await RequestAsync(peer, range, ArchiveKey(_profileId, peer, range), item);
        }
        private async Task SendUnavailableOfferAsync(string requesterPeer, string query, string device,
            string widget, long since, long until, string fingerprint, string reason)
        {
            var offer = Envelope();
            offer["targetInstallationId"] = requesterPeer; offer["queryId"] = query;
            offer["deviceId"] = device; offer["widgetId"] = widget;
            offer["since"] = since; offer["until"] = until;
            offer["sourcePointCount"] = 0; offer["sourceFingerprint"] = fingerprint ?? "";
            offer["available"] = false; offer["reason"] = reason;
            bool sent = await SendAsync("offer", offer);
            Log("offer unavailable query=" + query + " to=" + requesterPeer +
                " reason=" + reason + " published=" + sent);
        }

        private async Task HandleQueryAsync(string requesterPeer, JObject msg)
        {
            string query = (string)msg["queryId"] ?? "", device = (string)msg["deviceId"] ?? "";
            string widget = (string)msg["widgetId"] ?? "", fingerprint = (string)msg["sourceFingerprint"] ?? "";
            long since = (long?)msg["since"] ?? 0, until = (long?)msg["until"] ?? 0;
            string queryDetails = " query=" + query + " series=" + device + "/" + widget +
                " since=" + since.ToString(CultureInfo.InvariantCulture) +
                " until=" + until.ToString(CultureInfo.InvariantCulture);
            if (!ValidUuid(query) || device.Length == 0 || widget.Length == 0 ||
                since <= 0 || until < since || until - since > MaxRequestRangeMs)
            {
                Log("query ignored from=" + requesterPeer + " reason=invalid_query" + queryDetails);
                return;
            }
            var catalog = await LocalCatalogAsync();
            // The requested interval may span several daily archive files and this
            // peer may only hold a partial subset. Offer the aggregate availability
            // of every overlapping archive segment; the request handler reads the
            // actual points across all files with ReadRangeExactAsync.
            // A catalog fingerprint identifies one segment, not the peer's complete
            // series, so it must not prevent a partial or multi-file offer.
            var matchingRanges = catalog.Where(x => x.DeviceId == device && x.WidgetId == widget &&
                x.Until >= since && x.Since <= until).ToList();
            long availableCount = matchingRanges.Sum(x => (long)x.PointCount);
            int availablePointCount = (int)Math.Min(Int32.MaxValue, availableCount);
            if (matchingRanges.Count == 0 || availablePointCount <= 0)
            {
                Log("query no offer from=" + requesterPeer + " reason=no_overlapping_local_points" + queryDetails);
                await SendUnavailableOfferAsync(requesterPeer, query, device, widget, since, until, "",
                    "no_overlapping_local_points");
                return;
            }
            long availableSince = matchingRanges.Min(x => Math.Max(x.Since, since));
            long availableUntil = matchingRanges.Max(x => Math.Min(x.Until, until));
            string busyReason = null;
            lock (_gate)
            {
                if (IsPeerChannelBusyLocked(_profileId, requesterPeer)) busyReason = "peer_channel_busy";
                else if (ActiveChannelPeersLocked(_profileId).Count >= MaxActiveChannels) busyReason = "channel_limit";
            }
            if (busyReason != null)
            {
                Log("query no offer from=" + requesterPeer + " reason=" + busyReason + queryDetails);
                await SendUnavailableOfferAsync(requesterPeer, query, device, widget, since, until, fingerprint, busyReason);
                return;
            }
            var offer = Envelope();
            offer["targetInstallationId"] = requesterPeer; offer["queryId"] = query;
            offer["deviceId"] = device; offer["widgetId"] = widget;
            offer["since"] = availableSince; offer["until"] = availableUntil;
            offer["sourcePointCount"] = availablePointCount;
            // Empty fingerprint means this offer aggregates one or more local files.
            offer["sourceFingerprint"] = "";
            offer["available"] = true;
            if (await SendAsync("offer", offer))
                Log("offer sent query=" + query + " to=" + requesterPeer + " points=" + availablePointCount + " ranges=" + matchingRanges.Count +
                    " availableSince=" + availableSince + " availableUntil=" + availableUntil);
            else
                Log("offer publish failed query=" + query + " to=" + requesterPeer);
        }
        private void HandleOffer(string peer, JObject msg)
        {
            string query = (string)msg["queryId"] ?? "";
            int count = (int?)msg["sourcePointCount"] ?? 0;
            string fingerprint = (string)msg["sourceFingerprint"] ?? "";
            bool available = (bool?)msg["available"] ?? true;
            string reason = (string)msg["reason"] ?? "";
            long offeredSince = (long?)msg["since"] ?? 0;
            long offeredUntil = (long?)msg["until"] ?? 0;
            string rejectReason = null;
            lock (_gate)
            {
                if ((string)msg["targetInstallationId"] != _installationId)
                    rejectReason = "target_mismatch";
                else if (!ValidUuid(query))
                    rejectReason = "invalid_query_id";
                else if ((available && count <= 0) || (!available && count != 0))
                    rejectReason = "invalid_point_count";
                else
                {
                    PendingQuery pending;
                    if (!_pendingQueries.TryGetValue(query, out pending))
                        rejectReason = "no_pending_query";
                    else if ((string)msg["deviceId"] != pending.Device ||
                        (string)msg["widgetId"] != pending.Widget ||
                        !IntervalsOverlap(pending.Since, pending.Until, offeredSince, offeredUntil) ||
                        (fingerprint.Length > 0 && pending.Fingerprint.Length > 0 &&
                            fingerprint != pending.Fingerprint))
                        rejectReason = "query_mismatch";
                    else
                        pending.Offers[peer] = new QueryOffer {
                            Peer = peer, PointCount = count, Fingerprint = fingerprint,
                            Since = offeredSince, Until = offeredUntil,
                            Available = available, Reason = reason
                        };
                }
            }
            if (rejectReason != null)
            {
                Log("offer ignored query=" + query + " from=" + peer + " reason=" + rejectReason +
                    (rejectReason == "target_mismatch" ? " expected=" + _installationId + " actual=" + ((string)msg["targetInstallationId"] ?? "") : "") +
                    " requestedSince=" + (msg["since"] == null ? "-" : Convert.ToString(msg["since"], CultureInfo.InvariantCulture)) +
                    " requestedUntil=" + (msg["until"] == null ? "-" : Convert.ToString(msg["until"], CultureInfo.InvariantCulture)));
                return;
            }
            Log("offer " + (available ? "received" : "unavailable") + " query=" + query +
                " from=" + peer + " points=" + count + " reason=" + reason);
        }
        private static string ArchiveKey(string profile, string peer, HistoryAvailabilityRange range)
        {
            string source = String.IsNullOrEmpty(range.Fingerprint) ? peer : "";
            string value = String.Join("\0", new[] { profile, source, range.DeviceId, range.WidgetId,
                range.Since.ToString(CultureInfo.InvariantCulture), range.Until.ToString(CultureInfo.InvariantCulture),
                range.PointCount.ToString(CultureInfo.InvariantCulture), range.Fingerprint ?? "" });
            using (var sha = SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(value))).Replace("-", "").ToLowerInvariant();
        }
        private async Task<bool> RequestAsync(string peer, HistoryAvailabilityRange range, string archiveKey, QueuedRange item)
        {
            var transfer = new Incoming { Profile=_profileId, Peer=peer, RequestId=Guid.NewGuid().ToString("D").ToLowerInvariant(),
                Device=range.DeviceId, Widget=range.WidgetId, Since=range.Since, Until=range.Until,
                SourceCount=range.PointCount, SourceFingerprint=range.Fingerprint, ArchiveKey=archiveKey,
                StagingKey=Guid.NewGuid().ToString("D").ToLowerInvariant() };
            lock (_gate)
            {
                if (IsPeerChannelBusyLocked(_profileId, peer)) return false;
                if (ActiveChannelPeersLocked(_profileId).Count >= MaxActiveChannels) return false;
                _incoming[TransferKey(transfer.Profile,transfer.Peer,transfer.RequestId)] = transfer;
            }
            bool sent = false;
            try { sent = await SendRequestAsync(transfer); }
            catch (Exception ex) { Log("request publish failed request=" + transfer.RequestId + " error=" + ex.Message); }
            if (!sent)
            {
                lock (_gate) _incoming.Remove(TransferKey(transfer.Profile,transfer.Peer,transfer.RequestId));
                transfer.Completion.TrySetResult(false);
                return false;
            }
            _ = RetryRequestAsync(transfer);
            _ = ExpireIncomingAsync(transfer);
            bool completed = await transfer.Completion.Task;
            if (!completed)
                item.RetryDelayMs = transfer.FailureReason == "range_empty" ? 300000 : 15000;
            return completed;
        }
        private Task<bool> SendRequestAsync(Incoming t)
        {
            var msg=Envelope(); msg["requestId"]=t.RequestId; msg["targetInstallationId"]=t.Peer;
            msg["deviceId"]=t.Device; msg["widgetId"]=t.Widget; msg["since"]=t.Since; msg["until"]=t.Until;
            msg["sourcePointCount"]=t.SourceCount; msg["sourceFingerprint"]=t.SourceFingerprint ?? "";
            return SendAsync("request",msg);
        }
        private async Task ExpireIncomingAsync(Incoming t)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(90000));
            if (t.Completion.Task.IsCompleted) return;
            bool removed;
            lock (_gate)
                removed = _incoming.Remove(TransferKey(t.Profile, t.Peer, t.RequestId));
            if (!removed) return;
            await _history.DeleteStagedPointsAsync(t.StagingKey);
            try { await SendCancelAsync(t.Profile, t.Peer, t.RequestId, "receiver_timeout"); }
            catch (Exception ex) { Log("receiver timeout cancel failed request=" + t.RequestId + " error=" + ex.Message); }
            Log("incoming transfer expired request=" + t.RequestId);
            t.FailureReason = "receiver_timeout";
            t.Completion.TrySetResult(false);
        }

        private async Task RetryRequestAsync(Incoming t)
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(RetryMs));
                lock (_gate)
                {
                    if (!_incoming.ContainsKey(TransferKey(t.Profile,t.Peer,t.RequestId)) || t.ChunkCount > 0) return;
                    if (t.RequestAttempts++ >= 4) { _incoming.Remove(TransferKey(t.Profile,t.Peer,t.RequestId)); break; }
                }
                await SendRequestAsync(t);
            }
            await _history.DeleteStagedPointsAsync(t.StagingKey);
            await SendCancelAsync(t.Profile,t.Peer,t.RequestId,"request_timeout");
            Log("request timeout " + t.RequestId);
            t.FailureReason = "request_timeout";
            t.Completion.TrySetResult(false);
        }

        private async Task HandlePeriodRequestAsync(string peer, JObject msg)
        {
            string request = (string)msg["requestId"] ?? "";
            string device = (string)msg["deviceId"] ?? "";
            string widget = (string)msg["widgetId"] ?? "";
            long since = (long?)msg["since"] ?? 0, until = (long?)msg["until"] ?? 0;
            if (!ValidUuid(request) || device.Length == 0 || widget.Length == 0 ||
                since <= 0 || until < since || until - since > MaxRequestRangeMs) return;
            var direct = (JObject)msg.DeepClone();
            direct["targetInstallationId"] = _installationId;
            direct["periodBroadcast"] = true;
            await HandleRequestAsync(peer, direct);
        }

        private async Task HandleRequestAsync(string peer, JObject msg)
        {
            string request=(string)msg["requestId"] ?? "", target=(string)msg["targetInstallationId"] ?? "";
            string device=(string)msg["deviceId"] ?? "", widget=(string)msg["widgetId"] ?? "";
            long since=(long?)msg["since"] ?? 0, until=(long?)msg["until"] ?? 0;
            bool periodBroadcast = (bool?)msg["periodBroadcast"] ?? false;
            if (target != _installationId || !ValidUuid(request) || device.Length==0 || widget.Length==0 ||
                since<=0 || until<since || until-since>MaxRequestRangeMs) return;

            string transferKey = TransferKey(_profileId, peer, request);
            string rejectReason = null;
            bool reserved = false;
            lock (_gate)
            {
                Outgoing existing;
                if (_outgoing.TryGetValue(transferKey, out existing))
                {
                    if (existing.Peer != peer) rejectReason = "request_id_conflict";
                    else return;
                }
                else if (_preparingOutgoing.TryGetValue(transferKey, out string preparingPeer))
                {
                    if (preparingPeer != peer) rejectReason = "request_id_conflict";
                    else return;
                }
                else if (!_peers.ContainsKey(Key(_profileId,peer))) rejectReason = "peer_not_discovered";
                else
                {
                    if (!periodBroadcast && IsPeerChannelBusyLocked(_profileId, peer))
                        rejectReason = "source_busy";
                    else if (!periodBroadcast && ActiveChannelPeersLocked(_profileId, transferKey).Count >= MaxActiveChannels)
                        rejectReason = "channel_limit";
                    else
                    {
                        _preparingOutgoing[transferKey] = peer;
                        reserved = true;
                    }
                }
            }
            if (!reserved)
            {
                if (!String.IsNullOrEmpty(rejectReason))
                {
                    Log("request rejected request=" + request + " peer=" + peer + " reason=" + rejectReason);
                    await SendCancelAsync(_profileId, peer, request, rejectReason);
                }
                return;
            }

            try
            {
                var points=await _history.ReadRangeExactAsync(ProfileDeviceKey(_profileId,device),widget,since,until);
                if (points.Count == 0) points=await _history.ReadRangeExactAsync(device,widget,since,until);
                if (points.Count==0)
                {
                    if (!periodBroadcast) await SendCancelAsync(_profileId,peer,request,"range_empty");
                    else Log("period request silent empty peer=" + peer + " request=" + request);
                    return;
                }
                if (points.Count>MaxPoints || points.Any(p=>(p.RawValue ?? "").Length>MaxRawLength))
                {
                    if (!periodBroadcast) await SendCancelAsync(_profileId,peer,request,"range_too_large");
                    return;
                }
                var outgoing=new Outgoing { Profile=_profileId, Peer=peer, RequestId=request,
                    Device=device, Widget=widget, Since=since, Until=until, Points=points,
                    TotalPoints=points.Count, ChunkCount=(points.Count+ChunkPoints-1)/ChunkPoints };
                lock (_gate)
                {
                    string currentPeer;
                    if (_disposed || !_preparingOutgoing.TryGetValue(transferKey, out currentPeer) || currentPeer != peer)
                        return;
                    _outgoing[transferKey]=outgoing;
                }
                Log("request accepted request=" + request + " peer=" + peer + " points=" + points.Count +
                    " chunks=" + outgoing.ChunkCount);
                _ = SendOutgoingAsync(outgoing);
            }
            catch (Exception ex)
            {
                Log("archive read failed request=" + request + " peer=" + peer + " error=" + ex.Message);
                await SendCancelAsync(_profileId,peer,request,"archive_read_failed");
            }
            finally
            {
                lock (_gate) _preparingOutgoing.Remove(transferKey);
            }
        }

        private static string ChunkFingerprint(IList<HistoryPoint> points)
        {
            using (var sha=SHA256.Create())
            using (var ms=new MemoryStream())
            {
                foreach(var p in points)
                {
                    string prefix=p.Timestamp.ToString(CultureInfo.InvariantCulture)+":"+
                        BitConverter.DoubleToInt64Bits(p.Value).ToString(CultureInfo.InvariantCulture)+":"+
                        (p.RawValue ?? "").Length.ToString(CultureInfo.InvariantCulture)+":";
                    byte[] b=Encoding.UTF8.GetBytes(prefix); ms.Write(b,0,b.Length);
                    b=Encoding.UTF8.GetBytes(p.RawValue ?? ""); ms.Write(b,0,b.Length); ms.WriteByte(0);
                }
                return BitConverter.ToString(sha.ComputeHash(ms.ToArray())).Replace("-","").ToLowerInvariant();
            }
        }
        private bool IsOutgoingActive(Outgoing transfer)
        {
            lock (_gate)
            {
                Outgoing current;
                return _outgoing.TryGetValue(TransferKey(transfer.Profile, transfer.Peer, transfer.RequestId), out current) &&
                    Object.ReferenceEquals(current, transfer);
            }
        }

        private async Task SendOutgoingAsync(Outgoing t)
        {
            for(int index=0;index<t.ChunkCount;index++)
            {
                if (!IsOutgoingActive(t)) return;
                if(!await SendChunkAndWaitAsync(t,index))
                {
                    if (!IsOutgoingActive(t)) return;
                    await SendCancelAsync(t.Profile,t.Peer,t.RequestId,"chunk_retry_exhausted");
                    lock(_gate)_outgoing.Remove(TransferKey(t.Profile,t.Peer,t.RequestId));
                    _ = PumpRestoreQueueAsync();
                    return;
                }
            }
            for(int attempt=0;attempt<MaxRetries;attempt++)
            {
                if (!IsOutgoingActive(t)) return;
                var msg=Envelope(); msg["requestId"]=t.RequestId; msg["targetInstallationId"]=t.Peer;
                msg["chunkCount"]=t.ChunkCount; msg["totalPoints"]=t.TotalPoints;
                t.CompleteAck=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!await SendAsync("complete",msg))
                {
                    Log("complete publish not accepted request=" + t.RequestId + " attempt=" + (attempt + 1));
                    await Task.Delay(TimeSpan.FromMilliseconds(RetryMs));
                    continue;
                }
                var done=await Task.WhenAny(t.CompleteAck.Task,Task.Delay(TimeSpan.FromMilliseconds(RetryMs)));
                if(done==t.CompleteAck.Task)
                {
                    lock(_gate)_outgoing.Remove(TransferKey(t.Profile,t.Peer,t.RequestId));
                    _ = PumpRestoreQueueAsync();
                    return;
                }
            }
            lock(_gate)_outgoing.Remove(TransferKey(t.Profile,t.Peer,t.RequestId));
            Log("completion ack timeout " + t.RequestId);
            _ = PumpRestoreQueueAsync();
        }

        private async Task<bool> SendChunkAndWaitAsync(Outgoing t, int index)
        {
            for (int attempt=0; attempt<MaxRetries; attempt++)
            {
                if (!IsOutgoingActive(t)) return false;
                int start=index*ChunkPoints, take=Math.Min(ChunkPoints,t.Points.Count-start);
                var part=t.Points.Skip(start).Take(take).ToList();
                var msg=Envelope(); msg["requestId"]=t.RequestId; msg["targetInstallationId"]=t.Peer;
                msg["deviceId"]=t.Device; msg["widgetId"]=t.Widget; msg["since"]=t.Since; msg["until"]=t.Until;
                msg["chunkIndex"]=index; msg["chunkCount"]=t.ChunkCount; msg["totalPoints"]=t.TotalPoints;
                msg["fingerprint"]=ChunkFingerprint(part);
                msg["points"]=new JArray(part.Select(p=>(JObject)new JObject {
                    ["t"]=p.Timestamp, ["v"]=p.Value, ["r"]=p.RawValue ?? ""
                }));
                var ack=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                lock(t.Sync) t.ChunkAcks[index]=ack;
                if (!await SendAsync("chunk",msg))
                {
                    Log("chunk publish not accepted request=" + t.RequestId + " index=" + index + " attempt=" + (attempt + 1));
                    await Task.Delay(TimeSpan.FromMilliseconds(RetryMs));
                    continue;
                }
                var done=await Task.WhenAny(ack.Task,Task.Delay(TimeSpan.FromMilliseconds(RetryMs)));
                if(done==ack.Task && ack.Task.Result) return true;
                Log("chunk ACK timeout request=" + t.RequestId + " index=" + index + " attempt=" + (attempt + 1));
            }
            return false;
        }
        private async Task ResendMissingChunksAsync(Outgoing t, IList<int> indices)
        {
            foreach(int index in indices)
            {
                if (!IsOutgoingActive(t)) return;
                if(!await SendChunkAndWaitAsync(t,index))
                {
                    if (!IsOutgoingActive(t)) return;
                    await SendCancelAsync(t.Profile,t.Peer,t.RequestId,"chunk_retry_exhausted");
                    lock(_gate) _outgoing.Remove(TransferKey(t.Profile,t.Peer,t.RequestId));
                    return;
                }
            }
            for(int attempt=0;attempt<MaxRetries;attempt++)
            {
                if (!IsOutgoingActive(t)) return;
                var complete=Envelope(); complete["requestId"]=t.RequestId;
                complete["targetInstallationId"]=t.Peer; complete["chunkCount"]=t.ChunkCount;
                complete["totalPoints"]=t.TotalPoints; t.CompleteAck=new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (!await SendAsync("complete",complete))
                {
                    Log("complete publish not accepted request=" + t.RequestId + " retry=" + (attempt + 1));
                    await Task.Delay(TimeSpan.FromMilliseconds(RetryMs));
                    continue;
                }
                var done=await Task.WhenAny(t.CompleteAck.Task,Task.Delay(TimeSpan.FromMilliseconds(RetryMs)));
                if(done==t.CompleteAck.Task) { lock(_gate) _outgoing.Remove(TransferKey(t.Profile,t.Peer,t.RequestId)); return; }
            }
        }

        private async Task HandleChunkAsync(string peer, JObject msg)
        {
            if ((string)msg["targetInstallationId"] != _installationId) { Log("chunk ignored reason=target_mismatch peer=" + peer); return; }
            string request=(string)msg["requestId"] ?? "";
            Incoming t;
            lock(_gate)
            {
                if(!_incoming.TryGetValue(TransferKey(_profileId,peer,request),out t) || t.Peer!=peer)
                {
                    string device = (string)msg["deviceId"] ?? "";
                    string widget = (string)msg["widgetId"] ?? "";
                    long since = (long?)msg["since"] ?? 0, until = (long?)msg["until"] ?? 0;
                    bool collecting;
                    lock (_restoreBatchGate) collecting = _restoreBatchStartedAt != 0;
                    if (!collecting || device.Length == 0 || widget.Length == 0 ||
                        since <= 0 || until < since)
                    { Log("chunk ignored request=" + request + " reason=no_matching_incoming_transfer"); return; }
                    t = new Incoming { Profile = _profileId, Peer = peer, RequestId = request,
                        Device = device, Widget = widget, Since = since, Until = until,
                        StagingKey = Guid.NewGuid().ToString("D").ToLowerInvariant(), PeriodBroadcast = true };
                    _incoming[TransferKey(t.Profile, t.Peer, t.RequestId)] = t;
                    _ = ExpireIncomingAsync(t);
                    Log("period transfer opened request=" + request + " peer=" + peer +
                        " series=" + device + "/" + widget + " range=" + since + ".." + until);
                }
            }
            int index=(int?)msg["chunkIndex"] ?? -1, count=(int?)msg["chunkCount"] ?? 0, total=(int?)msg["totalPoints"] ?? -1;
            Log("chunk received request=" + request + " peer=" + peer + " index=" + index);
            string hash=(string)msg["fingerprint"] ?? "";
            var array=msg["points"] as JArray;
            if(count<1 || count>MaxChunks || index<0 || index>=count || total<0 || total>MaxPoints ||
                array==null || array.Count>ChunkPoints || !ValidHash(hash)) return;
            var points=new List<HistoryPoint>();
            foreach(var token in array)
            {
                var item=token as JObject; if(item==null)return;
                long timestamp=(long?)item["t"] ?? 0; double value=(double?)item["v"] ?? Double.NaN;
                string raw=(string)item["r"] ?? "";
                if(timestamp<t.Since || timestamp>t.Until || Double.IsNaN(value) || Double.IsInfinity(value) || raw.Length>MaxRawLength)return;
                points.Add(new HistoryPoint { Timestamp=timestamp, DeviceId=ProfileDeviceKey(t.Profile,t.Device), WidgetId=t.Widget, Value=value, RawValue=raw });
            }
            if(ChunkFingerprint(points)!=hash)return;
            await t.ImportGate.WaitAsync();
            try
            {
                bool duplicate;
                lock(_gate)
                {
                    Incoming current;
                    if (!_incoming.TryGetValue(TransferKey(t.Profile,t.Peer,request), out current) || !Object.ReferenceEquals(current,t)) return;
                    if(t.ChunkCount!=0 && (t.ChunkCount!=count || t.TotalPoints!=total))return;
                    string old; if(t.Hashes.TryGetValue(index,out old) && old!=hash)return;
                    duplicate = t.Hashes.ContainsKey(index);
                }
                if (duplicate)
                {
                    bool duplicateAckSent = await SendChunkAckAsync(peer,request,index,hash);
                    Log("chunk ACK sent request=" + request + " index=" + index +
                        " duplicate=true published=" + duplicateAckSent);
                    return;
                }
                bool staged = await _history.StagePointsAsync(t.StagingKey, points);
                if (!staged) return;
                lock(_gate)
                {
                    t.ChunkCount=count; t.TotalPoints=total; t.Hashes[index]=hash; t.PointCounts[index]=points.Count;
                    t.Imported+=points.Count;
                }
                _localCatalog=null;
                bool ackSent = await SendChunkAckAsync(peer,request,index,hash);
                Log("chunk ACK sent request=" + request + " index=" + index +
                    " duplicate=false published=" + ackSent +
                    " staged=" + t.Imported);
            }
            finally
            {
                t.ImportGate.Release();
            }
        }
        private Task<bool> SendChunkAckAsync(string peer,string request,int index,string hash)
        {
            var msg=Envelope(); msg["requestId"]=request; msg["targetInstallationId"]=peer;
            msg["chunkIndex"]=index; msg["fingerprint"]=hash; return SendAsync("ack",msg);
        }
        private void HandleAck(string peer,JObject msg)
        {
            if((string)msg["targetInstallationId"]!=_installationId)return;
            string request=(string)msg["requestId"] ?? "";
            Outgoing t; lock(_gate) if(!_outgoing.TryGetValue(TransferKey(_profileId,peer,request),out t) || t.Peer!=peer)return;
            if((bool?)msg["complete"]==true) { t.CompleteAck.TrySetResult(true); return; }
            var missing=msg["missing"] as JArray;
            if(missing!=null)
            {
                var indices=missing.Select(token => (int?)token ?? -1)
                    .Where(i => i >= 0 && i < t.ChunkCount).Distinct().ToList();
                if(indices.Count>0) _ = ResendMissingChunksAsync(t,indices);
                return;
            }
            int index=(int?)msg["chunkIndex"] ?? -1;
            if(index<0 || index>=t.ChunkCount)return;
            string receivedHash=(string)msg["fingerprint"] ?? "";
            int start=index*ChunkPoints, take=Math.Min(ChunkPoints,t.Points.Count-start);
            string expectedHash=ChunkFingerprint(t.Points.Skip(start).Take(take).ToList());
            if(!String.Equals(receivedHash,expectedHash,StringComparison.Ordinal))
            {
                Log("chunk ACK rejected request=" + request + " index=" + index + " reason=fingerprint_mismatch");
                return;
            }
            TaskCompletionSource<bool> ack;
            lock(t.Sync) if(t.ChunkAcks.TryGetValue(index,out ack)) ack.TrySetResult(true);
            Log("chunk ACK received request=" + request + " index=" + index);
        }
        private async Task HandleCompleteAsync(string peer,JObject msg)
        {
            if((string)msg["targetInstallationId"]!=_installationId)return;
            string request=(string)msg["requestId"] ?? "";
            Incoming t; lock(_gate) if(!_incoming.TryGetValue(TransferKey(_profileId,peer,request),out t) || t.Peer!=peer)return;
            int count=(int?)msg["chunkCount"] ?? 0,total=(int?)msg["totalPoints"] ?? -1;
            if(count<1 || count>MaxChunks || total<0 || total>MaxPoints)
            {
                await SendCancelAsync(t.Profile,peer,request,"invalid_complete_metadata");
                await _history.DeleteStagedPointsAsync(t.StagingKey);
                lock(_gate) _incoming.Remove(TransferKey(t.Profile,t.Peer,request));
                t.Completion.TrySetResult(false);
                return;
            }
            if (t.ChunkCount != count || t.TotalPoints != total)
            {
                await SendCancelAsync(t.Profile,peer,request,"transfer_metadata_mismatch");
                await _history.DeleteStagedPointsAsync(t.StagingKey);
                lock(_gate) _incoming.Remove(TransferKey(t.Profile,t.Peer,request));
                t.Completion.TrySetResult(false);
                return;
            }
            List<int> missing;
            lock(_gate) missing=Enumerable.Range(0,count).Where(i=>!t.Hashes.ContainsKey(i)).ToList();
            int received; lock(_gate) received=t.PointCounts.Values.Sum();
            if(missing.Count>0)
            {
                var m=Envelope(); m["requestId"]=request; m["targetInstallationId"]=peer;
                m["missing"]=new JArray(missing); await SendAsync("ack",m); return;
            }
            if(received!=total)
            {
                await SendCancelAsync(t.Profile,peer,request,"point_count_mismatch");
                await _history.DeleteStagedPointsAsync(t.StagingKey);
                lock(_gate) _incoming.Remove(TransferKey(t.Profile,t.Peer,request));
                t.Completion.TrySetResult(false);
                return;
            }
            var stagedPoints = await _history.ReadStagedPointsAsync(t.StagingKey);
            if (stagedPoints.Count != total)
            {
                Log("staging verification failed request=" + request + " staged=" + stagedPoints.Count + " expected=" + total);
                await SendCancelAsync(t.Profile, peer, request, "staging_point_count_mismatch");
                await _history.DeleteStagedPointsAsync(t.StagingKey);
                lock (_gate) _incoming.Remove(TransferKey(t.Profile, t.Peer, request));
                t.FailureReason = "staging_point_count_mismatch";
                t.Completion.TrySetResult(false);
                return;
            }
            if (t.PeriodBroadcast)
            {
                int batchPointCount;
                lock (_restoreBatchGate)
                {
                    if (_restoreBatchStartedAt == 0)
                    {
                        Log("period transfer arrived outside collection window request=" + request);
                        return;
                    }
                    _restoreBatchPoints.AddRange(stagedPoints);
                    _restoreBatchStagingKeys.Add(t.StagingKey);
                    _restoreBatchLastAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    batchPointCount = _restoreBatchPoints.Count;
                }
                lock (_gate) _incoming.Remove(TransferKey(t.Profile,t.Peer,request));
                var periodAck = Envelope(); periodAck["requestId"] = request;
                periodAck["targetInstallationId"] = peer; periodAck["complete"] = true;
                await SendAsync("ack", periodAck);
                Log("period transfer collected request=" + request + " peer=" + peer +
                    " points=" + total + " batchPoints=" + batchPointCount);
                t.Completion.TrySetResult(true);
                return;
            }

            var merged = await _history.ImportPointsAsync(stagedPoints);
            if (merged.FailedCount > 0 || merged.RejectedCount > 0)
            {
                Log("primary merge failed request=" + request + " imported=" + merged.ImportedCount +
                    " failed=" + merged.FailedCount + " rejected=" + merged.RejectedCount);
                return;
            }
            t.Imported = merged.ImportedCount; t.Duplicates = merged.DuplicateCount;
            await _history.DeleteStagedPointsAsync(t.StagingKey);
            lock(_gate) { _completedArchives[t.ArchiveKey]=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(); SaveCompletedArchives(); _incoming.Remove(TransferKey(t.Profile,t.Peer,request)); }
            var ack=Envelope(); ack["requestId"]=request; ack["targetInstallationId"]=peer; ack["complete"]=true;
            await SendAsync("ack",ack);
            Log("transfer complete request="+request+" points="+total+" imported="+t.Imported+" duplicates="+t.Duplicates);
            t.Completion.TrySetResult(true);
            _localCatalog=null;
        }
        private void HandleCancel(string peer,JObject msg)
        {
            if((string)msg["targetInstallationId"]!=_installationId)return;
            string request=(string)msg["requestId"] ?? "";
            Incoming incoming = null;
            lock(_gate)
            {
                if (_incoming.TryGetValue(TransferKey(_profileId,peer,request), out incoming) && incoming.Peer == peer)
                    _incoming.Remove(TransferKey(_profileId,peer,request));
                string preparingPeer;
                if (_preparingOutgoing.TryGetValue(TransferKey(_profileId,peer,request), out preparingPeer) && preparingPeer == peer)
                    _preparingOutgoing.Remove(TransferKey(_profileId,peer,request));
                Outgoing outgoing;
                if (_outgoing.TryGetValue(TransferKey(_profileId,peer,request), out outgoing) && outgoing.Peer == peer)
                    _outgoing.Remove(TransferKey(_profileId,peer,request));
            }
            string reason=(string)msg["reason"] ?? "";
            Log("transfer cancelled request="+request+" reason="+reason);
            _ = PumpRestoreQueueAsync();
            if (incoming != null)
            {
                _ = _history.DeleteStagedPointsAsync(incoming.StagingKey);
                incoming.FailureReason = reason;
                incoming.Completion.TrySetResult(false);
            }
        }
        private Task<bool> SendCancelAsync(string profile,string peer,string request,string reason)
        {
            var msg=Envelope(); msg["requestId"]=request; msg["targetInstallationId"]=peer; msg["reason"]=(reason ?? "").Substring(0,Math.Min(160,(reason ?? "").Length));
            return SendAsync("cancel",msg);
        }

        private async Task FinalizeRestoreBatchAfterWindowAsync(string profile)
        {
            while (!_disposed && profile == _profileId)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(RestoreQuietMs));
                List<HistoryPoint> collected = null;
                List<string> stagingKeys = null;
                lock (_restoreBatchGate)
                {
                    if (_restoreBatchStartedAt == 0) return;
                    long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    bool maxElapsed = now - _restoreBatchStartedAt >= RestoreMaxWaitMs;
                    bool quiet = _restoreBatchLastAt > 0 && now - _restoreBatchLastAt >= RestoreQuietMs;
                    if (!maxElapsed && !quiet) continue;
                    collected = _restoreBatchPoints.ToList();
                    stagingKeys = _restoreBatchStagingKeys.ToList();
                    _restoreBatchPoints.Clear();
                    _restoreBatchStagingKeys.Clear();
                    _restoreBatchStartedAt = 0;
                    _restoreBatchLastAt = 0;
                }
                if (collected.Count == 0)
                {
                    Log("period collection window closed with no responses profile=" + profile);
                    return;
                }

                try
                {
                    var configs = _history.GraphConfigs();
                    var anchors = new Dictionary<string, long?>(StringComparer.Ordinal);
                    foreach (var group in collected.GroupBy(p => p.DeviceId + "\u001f" + p.WidgetId))
                    {
                        var first = group.First();
                        var saved = await _history.LoadAsync(first.DeviceId, first.WidgetId, 0);
                        anchors[group.Key] = saved.Count == 0 ? (long?)null : saved.Max(p => p.Timestamp);
                    }
                    var selected = HistorySyncPointReducer.Select(
                        collected,
                        point => point.Timestamp,
                        point => point.DeviceId + "\u001f" + point.WidgetId,
                        point => {
                            var config = configs.FirstOrDefault(x =>
                                x.DeviceId == point.DeviceId && x.WidgetId == point.WidgetId);
                            if (config == null)
                            {
                                string prefix = String.IsNullOrWhiteSpace(profile) ? "" : profile + "::";
                                string raw = point.DeviceId.StartsWith(prefix, StringComparison.Ordinal)
                                    ? point.DeviceId.Substring(prefix.Length) : point.DeviceId;
                                config = configs.FirstOrDefault(x => x.DeviceId == raw && x.WidgetId == point.WidgetId);
                            }
                            return config == null ? 1800000L : config.IntervalMs;
                        },
                        series => anchors.ContainsKey(series) ? anchors[series] : null);
                    HistoryImportResult merged = null;
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        merged = await _history.ImportPointsAsync(selected.ToList());
                        if (merged.FailedCount == 0 && merged.RejectedCount == 0) break;
                        if (attempt < 2) await Task.Delay(TimeSpan.FromMilliseconds(RetryMs));
                    }
                    bool imported = merged != null && merged.FailedCount == 0 && merged.RejectedCount == 0;
                    if (imported)
                    {
                        foreach (string stagingKey in stagingKeys)
                            await _history.DeleteStagedPointsAsync(stagingKey);
                    }
                    Log("period batch finalized profile=" + profile + " received=" + collected.Count +
                        " selected=" + selected.Count + " imported=" + (merged == null ? 0 : merged.ImportedCount) +
                        " duplicates=" + (merged == null ? 0 : merged.DuplicateCount) +
                        " rejected=" + (merged == null ? 0 : merged.RejectedCount) +
                        " failed=" + (merged == null ? 0 : merged.FailedCount) +
                        " stagingRetained=" + (!imported));
                }
                catch (Exception ex) { Log("period batch finalize failed profile=" + profile + " error=" + ex.Message); }
                return;
            }
        }

        private void LoadCompletedArchives()
        {
            try
            {
                object raw;
                if(!ApplicationData.Current.LocalSettings.Values.TryGetValue("history_sync_completed_archives_v1",out raw))return;
                foreach(var item in JArray.Parse(Convert.ToString(raw) ?? "[]").OfType<JObject>())
                {
                    string key=(string)item["k"] ?? ""; long at=(long?)item["t"] ?? 0;
                    if(key.Length>0 && at>0)_completedArchives[key]=at;
                }
            }
            catch { }
        }
        private void SaveCompletedArchives()
        {
            try
            {
                // LocalSettings values have a small per-value limit. Keep a compact
                // recent dedupe window rather than silently losing every marker write.
                var array=new JArray(_completedArchives.OrderByDescending(x=>x.Value).Take(48)
                    .Select(x=>(JObject)new JObject { ["k"]=x.Key, ["t"]=x.Value }));
                ApplicationData.Current.LocalSettings.Values["history_sync_completed_archives_v1"]=array.ToString(Formatting.None);
            }
            catch { }
        }
        public void Dispose()
        {
            if(_disposed)return; _disposed=true; OnDisconnected();
            _mqtt.HistorySyncMessage-=OnMqttMessage;
        }
    }
}

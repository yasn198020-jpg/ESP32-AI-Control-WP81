using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Windows.Storage;

namespace ESP32AIControl.WP81.Core.History
{
    public sealed class LocalMeasurementStore : IMeasurementStore
    {
        private const string FileName = "measurements.tsv";
        private const int AppendBatchSize = 16;
        private const int MaxPendingLines = 1024;
        private readonly SemaphoreSlim _appendGate = new SemaphoreSlim(1, 1);
        private readonly object _pendingLock = new object();
        private readonly List<string> _pendingLines = new List<string>();
        private bool _flushScheduled;

        public event Action<string> Diagnostic;

        public async Task AppendAsync(MeasurementPoint point)
        {
            if (point == null) return;

            var line = Escape(point.Timestamp.UtcDateTime.ToString("o", CultureInfo.InvariantCulture)) + "\t" +
                       Escape(point.DeviceId) + "\t" +
                       Escape(point.WidgetId) + "\t" +
                       Escape(point.Value) + "\r\n";

            bool flushNow;
            bool scheduleFlush = false;
            lock (_pendingLock)
            {
                if (_pendingLines.Count >= MaxPendingLines)
                    throw new IOException("Очередь записи истории переполнена; запись измерения отклонена.");
                _pendingLines.Add(line);
                flushNow = _pendingLines.Count >= AppendBatchSize;
                if (!_flushScheduled)
                {
                    _flushScheduled = true;
                    scheduleFlush = true;
                }
            }

            if (scheduleFlush) _ = FlushAfterDelayAsync(500);
            if (flushNow) await FlushAsync();
        }

        public async Task FlushAsync()
        {
            await _appendGate.WaitAsync();
            try
            {
                List<string> batch;
                lock (_pendingLock)
                {
                    if (_pendingLines.Count == 0)
                    {
                        _flushScheduled = false;
                        return;
                    }

                    batch = new List<string>(_pendingLines);
                    _pendingLines.Clear();
                    _flushScheduled = false;
                }

                try
                {
                    var file = await GetFileAsync(true);
                    await FileIO.AppendTextAsync(file, string.Concat(batch));
                }
                catch
                {
                    lock (_pendingLock)
                    {
                        _pendingLines.InsertRange(0, batch);
                        if (!_flushScheduled)
                        {
                            _flushScheduled = true;
                            _ = FlushAfterDelayAsync(5000);
                        }
                    }
                    throw;
                }

                lock (_pendingLock)
                {
                    if (_pendingLines.Count > 0 && !_flushScheduled)
                    {
                        _flushScheduled = true;
                        _ = FlushAfterDelayAsync(500);
                    }
                }
            }
            finally
            {
                _appendGate.Release();
            }
        }

        private async Task FlushAfterDelayAsync(int delayMs)
        {
            await Task.Delay(delayMs);
            try
            {
                await FlushAsync();
            }
            catch (Exception ex)
            {
                var handler = Diagnostic;
                if (handler != null) handler("Не удалось сохранить измерения: " + ex.Message);
            }
        }

        public async Task<IList<MeasurementPoint>> ReadAsync(
            string deviceId, string widgetId, DateTimeOffset from, DateTimeOffset to)
        {
            await FlushAsync();
            await _appendGate.WaitAsync();
            try
            {
                var result = new List<MeasurementPoint>();
                StorageFile file;

                try { file = await GetFileAsync(false); }
                catch (FileNotFoundException) { return result; }

                var text = await FileIO.ReadTextAsync(file);
                var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);

                foreach (var line in lines)
                {
                    var parts = line.Split(new[] { '\t' });
                    if (parts.Length < 4) continue;

                    DateTime timestamp;
                    if (!DateTime.TryParseExact(parts[0], "o", CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out timestamp))
                        continue;

                    var pointTime = new DateTimeOffset(timestamp.ToUniversalTime());
                    if (pointTime < from || pointTime > to) continue;
                    if (!string.Equals(Unescape(parts[1]), deviceId ?? string.Empty, StringComparison.Ordinal))
                        continue;
                    if (!string.Equals(Unescape(parts[2]), widgetId ?? string.Empty, StringComparison.Ordinal))
                        continue;

                    result.Add(new MeasurementPoint
                    {
                        DeviceId = Unescape(parts[1]),
                        WidgetId = Unescape(parts[2]),
                        Value = Unescape(parts[3]),
                        Timestamp = pointTime
                    });
                }

                result.Sort(delegate(MeasurementPoint a, MeasurementPoint b)
                {
                    return a.Timestamp.CompareTo(b.Timestamp);
                });
                return result;
            }
            finally
            {
                _appendGate.Release();
            }
        }

        public async Task<IList<MeasurementPoint>> ReadAllAsync(DateTimeOffset from, DateTimeOffset to)
        {
            await FlushAsync();
            await _appendGate.WaitAsync();
            try
            {
                var result = new List<MeasurementPoint>();
                StorageFile file;
                try { file = await GetFileAsync(false); }
                catch (FileNotFoundException) { return result; }

                var text = await FileIO.ReadTextAsync(file);
                var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines)
                {
                    var parts = line.Split(new[] { '\t' });
                    if (parts.Length < 4) continue;
                    DateTime timestamp;
                    if (!DateTime.TryParseExact(parts[0], "o", CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out timestamp)) continue;
                    var pointTime = new DateTimeOffset(timestamp.ToUniversalTime());
                    if (pointTime < from || pointTime > to) continue;
                    result.Add(new MeasurementPoint
                    {
                        Timestamp = pointTime,
                        DeviceId = Unescape(parts[1]),
                        WidgetId = Unescape(parts[2]),
                        Value = Unescape(parts[3])
                    });
                }
                result.Sort(delegate(MeasurementPoint a, MeasurementPoint b)
                {
                    return a.Timestamp.CompareTo(b.Timestamp);
                });
                return result;
            }
            finally
            {
                _appendGate.Release();
            }
        }

        public async Task DeleteBeforeAsync(DateTimeOffset timestamp)
        {
            await FlushAsync();
            await _appendGate.WaitAsync();
            try
            {
                StorageFile file;
                try { file = await GetFileAsync(false); }
                catch (FileNotFoundException) { return; }

                var text = await FileIO.ReadTextAsync(file);
                var lines = text.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                var keep = new List<string>();

                foreach (var line in lines)
                {
                    var parts = line.Split(new[] { '\t' });
                    if (parts.Length < 4) continue;

                    DateTime timestampValue;
                    if (!DateTime.TryParseExact(parts[0], "o", CultureInfo.InvariantCulture,
                        DateTimeStyles.RoundtripKind, out timestampValue))
                        continue;

                    if (new DateTimeOffset(timestampValue.ToUniversalTime()) >= timestamp)
                        keep.Add(line);
                }

                await FileIO.WriteTextAsync(file, string.Join("\r\n", keep) + (keep.Count == 0 ? string.Empty : "\r\n"));
            }
            finally
            {
                _appendGate.Release();
            }
        }

        private static async Task<StorageFile> GetFileAsync(bool create)
        {
            if (!create)
                return await ApplicationData.Current.LocalFolder.GetFileAsync(FileName);

            return await ApplicationData.Current.LocalFolder.CreateFileAsync(
                FileName, CreationCollisionOption.OpenIfExists);
        }

        private static string Escape(string value)
        {
            return (value ?? string.Empty).Replace("\\", "\\\\").Replace("\t", " ").Replace("\r", " ").Replace("\n", " ");
        }

        private static string Unescape(string value)
        {
            return (value ?? string.Empty).Replace("\\\\", "\\");
        }
    }
}
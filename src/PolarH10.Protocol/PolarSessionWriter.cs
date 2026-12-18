using System.Globalization;
using System.Text;
using PolarH10.Protocol.Models;

namespace PolarH10.Protocol;

/// <summary>
/// Drop-in Polar Sensor Logger-compatible session writer for _RR.txt, _ACC.txt, and optional _HR.txt.
/// Guarantees automatic segment rotation on reconnects or gaps exceeding the configured threshold
/// so downstream parsers (e.g. RdiCalculator.Core.Parsing.PolarLogParser) experience zero timestamp drift.
/// </summary>
public sealed class PolarSessionWriter : IDisposable
{
    public const string RrHeader = "Phone timestamp;RR-interval [ms]";
    public const string AccHeader = "Phone timestamp;sensor timestamp [ns];X [mg];Y [mg];Z [mg]";
    public const string HrHeader = "Phone timestamp;HR [bpm]";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly ISessionOutputStore _store;
    private readonly RecordingConfig _config;
    private readonly object _sync = new();

    private Stream? _rrStream;
    private StreamWriter? _rrWriter;
    private string? _rrFileName;
    private long _rrBytes;

    private Stream? _accStream;
    private StreamWriter? _accWriter;
    private string? _accFileName;
    private long _accBytes;

    private Stream? _hrStream;
    private StreamWriter? _hrWriter;
    private string? _hrFileName;
    private long _hrBytes;

    private int _segmentIndex;
    private DateTime? _lastSegmentStamp;
    private DateTime? _lastDataTimeLocal;
    private DateTime? _lastWrittenRrPhoneLocal;
    private DateTime? _lastWrittenAccPhoneLocal;
    private DateTime? _lastWrittenHrPhoneLocal;
    private bool _rotatePending;
    private bool _disposed;

    public PolarSessionWriter(ISessionOutputStore store, RecordingConfig config)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _config = config ?? throw new ArgumentNullException(nameof(config));
    }

    public int SegmentIndex
    {
        get { lock (_sync) return _segmentIndex; }
    }

    public ActiveSegmentInfo GetActiveSegmentInfo()
    {
        lock (_sync)
        {
            return new ActiveSegmentInfo(
                _segmentIndex,
                _rrFileName,
                _rrBytes,
                _accFileName,
                _accBytes,
                _hrFileName,
                _hrBytes);
        }
    }

    /// <summary>
    /// Formats a Polar Sensor Logger-compatible filename:
    /// Polar_H10_&lt;DeviceId&gt;_yyyyMMdd_HHmmss_&lt;STREAM&gt;.txt
    /// </summary>
    public static string BuildSegmentFileName(string deviceId, DateTime segmentStartLocal, string streamSuffix)
    {
        var safeId = string.IsNullOrWhiteSpace(deviceId) ? "UNKNOWN" : deviceId.Trim().ToUpperInvariant();
        var stamp = segmentStartLocal.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        return $"Polar_H10_{safeId}_{stamp}_{streamSuffix}.txt";
    }

    /// <summary>
    /// Formats a local wall-clock timestamp matching Polar Sensor Logger ISO-8601 format (no timezone suffix).
    /// </summary>
    public static string FormatPhoneTimestamp(DateTime localTime) =>
        localTime.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture);

    /// <summary>
    /// Marks the active segment to close immediately and rotate to fresh timestamped files
    /// when the next sample arrives (called on BLE disconnect/reconnect).
    /// </summary>
    public void RequestSegmentRotation()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            CloseCurrentSegmentLocked();
            _lastDataTimeLocal = null;
            _rotatePending = true;
        }
    }

    /// <summary>
    /// Writes a parsed HR/RR packet (0x2A37) into _RR.txt (if enabled) and _HR.txt (if enabled).
    /// </summary>
    public void WriteHrMeasurement(HrMeasurementPacket packet)
    {
        ArgumentNullException.ThrowIfNull(packet);

        lock (_sync)
        {
            ThrowIfDisposed();

            if (!_config.LogRr && !_config.LogHr)
                return;

            // Anchor gap detection to the earliest sample in this packet
            var anchorTime = packet.RrSamples.Count > 0
                ? packet.RrSamples[0].PhoneTimestampLocal
                : packet.HeartRate.PhoneTimestampLocal;

            EnsureSegmentReadyLocked(anchorTime);

            if (_config.LogRr && _rrWriter is not null && packet.RrSamples.Count > 0)
            {
                foreach (var rr in packet.RrSamples)
                {
                    var ts = ClampMonotonicMs(rr.PhoneTimestampLocal, ref _lastWrittenRrPhoneLocal);
                    var line = $"{FormatPhoneTimestamp(ts)};{rr.IntervalMs.ToString(CultureInfo.InvariantCulture)}\n";
                    _rrWriter.Write(line);
                    _rrBytes += Utf8NoBom.GetByteCount(line);
                }
            }

            if (_config.LogHr && _hrWriter is not null)
            {
                var ts = ClampMonotonicMs(packet.HeartRate.PhoneTimestampLocal, ref _lastWrittenHrPhoneLocal);
                var line = $"{FormatPhoneTimestamp(ts)};{packet.HeartRate.HeartRateBpm.ToString(CultureInfo.InvariantCulture)}\n";
                _hrWriter.Write(line);
                _hrBytes += Utf8NoBom.GetByteCount(line);
            }

            _lastDataTimeLocal = packet.HeartRate.PhoneTimestampLocal;
        }
    }

    /// <summary>
    /// Writes parsed PMD ACC samples into _ACC.txt (if enabled).
    /// </summary>
    public void WriteAccSamples(IReadOnlyList<AccSample> samples)
    {
        ArgumentNullException.ThrowIfNull(samples);
        if (samples.Count == 0)
            return;

        lock (_sync)
        {
            ThrowIfDisposed();

            if (!_config.LogAcc)
                return;

            EnsureSegmentReadyLocked(samples[0].PhoneTimestampLocal);

            if (_accWriter is not null)
            {
                foreach (var s in samples)
                {
                    var ts = ClampMonotonicMs(s.PhoneTimestampLocal, ref _lastWrittenAccPhoneLocal);
                    var line = string.Create(
                        CultureInfo.InvariantCulture,
                        $"{FormatPhoneTimestamp(ts)};{s.SensorTimestampNs};{s.X};{s.Y};{s.Z}\n");
                    _accWriter.Write(line);
                    _accBytes += Utf8NoBom.GetByteCount(line);
                }
            }

            _lastDataTimeLocal = samples[^1].PhoneTimestampLocal;
        }
    }

    /// <summary>
    /// Flushes all currently open writers to durable storage.
    /// </summary>
    public void Flush()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            FlushWriterSafe(_rrWriter, _rrStream);
            FlushWriterSafe(_accWriter, _accStream);
            FlushWriterSafe(_hrWriter, _hrStream);
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
                return;

            CloseCurrentSegmentLocked();
            _disposed = true;
        }
    }

    private void EnsureSegmentReadyLocked(DateTime sampleTimeLocal)
    {
        var hasOpenSegment = _rrWriter is not null || _accWriter is not null || _hrWriter is not null;

        if (!hasOpenSegment || _rotatePending)
        {
            OpenNewSegmentLocked(sampleTimeLocal);
            return;
        }

        if (_lastDataTimeLocal.HasValue && _config.SegmentRotationGapSeconds > 0.0)
        {
            var gapSeconds = (sampleTimeLocal - _lastDataTimeLocal.Value).TotalSeconds;
            if (gapSeconds > _config.SegmentRotationGapSeconds)
            {
                CloseCurrentSegmentLocked();
                OpenNewSegmentLocked(sampleTimeLocal);
            }
        }
    }

    private void OpenNewSegmentLocked(DateTime segmentStartLocal)
    {
        // Prevent filename collisions if two segments rotate within the same clock second
        var truncated = new DateTime(
            segmentStartLocal.Year,
            segmentStartLocal.Month,
            segmentStartLocal.Day,
            segmentStartLocal.Hour,
            segmentStartLocal.Minute,
            segmentStartLocal.Second,
            segmentStartLocal.Kind);

        if (_lastSegmentStamp.HasValue && truncated <= _lastSegmentStamp.Value)
            truncated = _lastSegmentStamp.Value.AddSeconds(1);

        _lastSegmentStamp = truncated;
        _segmentIndex++;
        _rotatePending = false;
        _lastWrittenRrPhoneLocal = null;
        _lastWrittenAccPhoneLocal = null;
        _lastWrittenHrPhoneLocal = null;

        if (_config.LogRr)
        {
            _rrFileName = BuildSegmentFileName(_config.DeviceId, truncated, "RR");
            _rrStream = _store.OpenNewFile(_rrFileName);
            _rrWriter = new StreamWriter(_rrStream, Utf8NoBom, bufferSize: 8192, leaveOpen: false) { NewLine = "\n" };
            var header = RrHeader + "\n";
            _rrWriter.Write(header);
            _rrBytes = Utf8NoBom.GetByteCount(header);
        }

        if (_config.LogAcc)
        {
            _accFileName = BuildSegmentFileName(_config.DeviceId, truncated, "ACC");
            _accStream = _store.OpenNewFile(_accFileName);
            _accWriter = new StreamWriter(_accStream, Utf8NoBom, bufferSize: 16384, leaveOpen: false) { NewLine = "\n" };
            var header = AccHeader + "\n";
            _accWriter.Write(header);
            _accBytes = Utf8NoBom.GetByteCount(header);
        }

        if (_config.LogHr)
        {
            _hrFileName = BuildSegmentFileName(_config.DeviceId, truncated, "HR");
            _hrStream = _store.OpenNewFile(_hrFileName);
            _hrWriter = new StreamWriter(_hrStream, Utf8NoBom, bufferSize: 4096, leaveOpen: false) { NewLine = "\n" };
            var header = HrHeader + "\n";
            _hrWriter.Write(header);
            _hrBytes = Utf8NoBom.GetByteCount(header);
        }
    }

    private void CloseCurrentSegmentLocked()
    {
        DisposeWriterSafe(ref _rrWriter, ref _rrStream);
        DisposeWriterSafe(ref _accWriter, ref _accStream);
        DisposeWriterSafe(ref _hrWriter, ref _hrStream);
    }

    private static void FlushWriterSafe(StreamWriter? writer, Stream? stream)
    {
        if (writer is null)
            return;

        writer.Flush();
        if (stream is FileStream fs)
            fs.Flush(flushToDisk: false);
        else
            stream?.Flush();
    }

    private static void DisposeWriterSafe(ref StreamWriter? writer, ref Stream? stream)
    {
        if (writer is not null)
        {
            try { writer.Flush(); } catch { }
            try { writer.Dispose(); } catch { }
            writer = null;
        }

        if (stream is not null)
        {
            try { stream.Dispose(); } catch { }
            stream = null;
        }
    }

    private static DateTime ClampMonotonicMs(DateTime candidate, ref DateTime? lastWritten)
    {
        // Truncate to whole milliseconds matching the formatted output precision (yyyy-MM-ddTHH:mm:ss.fff)
        var truncatedTicks = candidate.Ticks - (candidate.Ticks % TimeSpan.TicksPerMillisecond);
        var normalized = new DateTime(truncatedTicks, candidate.Kind);

        if (lastWritten.HasValue && normalized <= lastWritten.Value)
            normalized = lastWritten.Value.AddMilliseconds(1);

        lastWritten = normalized;
        return normalized;
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }
}

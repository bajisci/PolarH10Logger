using System.Globalization;
using System.Text;

namespace PolarH10.Protocol;

/// <summary>
/// Structured timestamped diagnostic event logger appending to polar_logger_log.txt.
/// </summary>
public sealed class DiagnosticLogWriter
{
    public const string DefaultLogFileName = "polar_logger_log.txt";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private readonly ISessionOutputStore _store;
    private readonly string _fileName;
    private readonly object _sync = new();

    public DiagnosticLogWriter(ISessionOutputStore store, string fileName = DefaultLogFileName)
    {
        _store = store ?? throw new ArgumentNullException(nameof(store));
        _fileName = string.IsNullOrWhiteSpace(fileName) ? DefaultLogFileName : fileName;
    }

    public event Action<string>? EntryLogged;

    public void Log(string category, string message)
    {
        var stamp = DateTime.Now.ToString("yyyy-MM-dd'T'HH:mm:ss.fff", CultureInfo.InvariantCulture);
        var line = $"[{stamp}] [{category}] {message}";

        lock (_sync)
        {
            try
            {
                using var stream = _store.OpenAppendFile(_fileName);
                using var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 1024, leaveOpen: false) { NewLine = "\n" };
                writer.WriteLine(line);
                writer.Flush();
            }
            catch
            {
                // Diagnostic logging must never crash an active BLE recording session.
            }
        }

        EntryLogged?.Invoke(line);
    }
}

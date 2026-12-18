namespace PolarH10.Protocol;

/// <summary>
/// Abstraction for opening writable output streams for session data files and diagnostic logs.
/// Allows desktop/unit tests to use standard <see cref="FileStream"/> while Android 10-15+ can
/// write directly into public Documents/PolarLogs/ via MediaStore without dangerous storage permissions.
/// </summary>
public interface ISessionOutputStore
{
    /// <summary>
    /// Opens a new writable stream for a recording segment file (e.g. "Polar_H10_12345678_20261217_223000_RR.txt").
    /// </summary>
    Stream OpenNewFile(string fileName);

    /// <summary>
    /// Opens a writable stream for appending to a persistent file (e.g. "polar_logger_log.txt").
    /// </summary>
    Stream OpenAppendFile(string fileName);
}

/// <summary>
/// Standard filesystem implementation of <see cref="ISessionOutputStore"/>.
/// </summary>
public sealed class FileSystemSessionOutputStore : ISessionOutputStore
{
    public string OutputDirectory { get; }

    public FileSystemSessionOutputStore(string outputDirectory)
    {
        if (string.IsNullOrWhiteSpace(outputDirectory))
            throw new ArgumentException("Output directory cannot be empty.", nameof(outputDirectory));

        OutputDirectory = outputDirectory;
    }

    public Stream OpenNewFile(string fileName)
    {
        Directory.CreateDirectory(OutputDirectory);
        var path = Path.Combine(OutputDirectory, fileName);
        return new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 16384);
    }

    public Stream OpenAppendFile(string fileName)
    {
        Directory.CreateDirectory(OutputDirectory);
        var path = Path.Combine(OutputDirectory, fileName);
        return new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read, bufferSize: 4096);
    }
}

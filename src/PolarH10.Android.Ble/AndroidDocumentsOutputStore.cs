using Android.Content;
using Android.OS;
using Android.Provider;
using PolarH10.Protocol;
using AndroidEnv = Android.OS.Environment;
using AndroidUri = Android.Net.Uri;

namespace PolarH10.Android.Ble;

/// <summary>
/// Writes Polar session files and diagnostic logs directly to Android's public
/// Documents/PolarLogs/ directory so Syncthing and USB MTP work out of the box.
/// Uses MediaStore on Android 10+ (API 29+) so zero dangerous storage permissions are required.
/// </summary>
public sealed class AndroidDocumentsOutputStore : ISessionOutputStore
{
    public const string RelativeSubFolder = "PolarLogs";

    private readonly Context _context;

    public AndroidDocumentsOutputStore(Context context)
    {
        _context = context.ApplicationContext ?? context;
    }

    public string DisplayDirectory => $"Documents/{RelativeSubFolder}/";

    public Stream OpenNewFile(string fileName)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            var stream = TryOpenMediaStoreStream(fileName, append: false);
            if (stream is not null)
                return stream;
        }

        return OpenDirectFallback(fileName, append: false);
    }

    public Stream OpenAppendFile(string fileName)
    {
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            var stream = TryOpenMediaStoreStream(fileName, append: true);
            if (stream is not null)
                return stream;
        }

        return OpenDirectFallback(fileName, append: true);
    }

    private Stream? TryOpenMediaStoreStream(string fileName, bool append)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29))
            return null;

        try
        {
            var resolver = _context.ContentResolver;
            if (resolver is null)
                return null;

            var collection = MediaStore.Files.GetContentUri(MediaStore.VolumeExternalPrimary);
            if (collection is null)
                return null;

            var relPath = $"{AndroidEnv.DirectoryDocuments}/{RelativeSubFolder}/";

            AndroidUri? existingUri = null;
            if (append)
            {
                existingUri = FindExistingMediaStoreUri(resolver, collection, fileName, relPath);
            }

            AndroidUri? targetUri = existingUri;
            if (targetUri is null)
            {
                using var values = new ContentValues();
                values.Put(MediaStore.IMediaColumns.DisplayName, fileName);
                values.Put(MediaStore.IMediaColumns.MimeType, "text/plain");
                values.Put(MediaStore.IMediaColumns.RelativePath, relPath);
                targetUri = resolver.Insert(collection, values);
            }

            if (targetUri is null)
                return null;

            return resolver.OpenOutputStream(targetUri, append ? "wa" : "wt");
        }
        catch
        {
            return null;
        }
    }

    private static AndroidUri? FindExistingMediaStoreUri(
        ContentResolver resolver,
        AndroidUri collection,
        string fileName,
        string relPath)
    {
        if (!OperatingSystem.IsAndroidVersionAtLeast(29))
            return null;

        string[] projection = [IBaseColumns.Id];
        const string selection = $"{MediaStore.IMediaColumns.DisplayName} = ? AND {MediaStore.IMediaColumns.RelativePath} = ?";
        string[] selectionArgs = [fileName, relPath];

        using var cursor = resolver.Query(collection, projection, selection, selectionArgs, null);
        if (cursor is not null && cursor.MoveToFirst())
        {
            var idIdx = cursor.GetColumnIndex(IBaseColumns.Id);
            if (idIdx >= 0)
            {
                var id = cursor.GetLong(idIdx);
                return ContentUris.WithAppendedId(collection, id);
            }
        }

        return null;
    }

    private Stream OpenDirectFallback(string fileName, bool append)
    {
        string baseDir;
        try
        {
#pragma warning disable CA1422
            var publicDocs = global::Android.OS.Environment.GetExternalStoragePublicDirectory(global::Android.OS.Environment.DirectoryDocuments);
#pragma warning restore CA1422
            baseDir = publicDocs is not null
                ? Path.Combine(publicDocs.AbsolutePath, RelativeSubFolder)
                : Path.Combine(_context.GetExternalFilesDir(global::Android.OS.Environment.DirectoryDocuments)?.AbsolutePath ?? _context.FilesDir!.AbsolutePath, RelativeSubFolder);

            Directory.CreateDirectory(baseDir);
            var fullPath = Path.Combine(baseDir, fileName);
            return new FileStream(fullPath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 16384);
        }
        catch
        {
            // Ultimate fallback to app-specific external Documents/PolarLogs so recording is never lost
            var appDocs = _context.GetExternalFilesDir(global::Android.OS.Environment.DirectoryDocuments)?.AbsolutePath
                ?? _context.FilesDir!.AbsolutePath;
            baseDir = Path.Combine(appDocs, RelativeSubFolder);
            Directory.CreateDirectory(baseDir);
            var fullPath = Path.Combine(baseDir, fileName);
            return new FileStream(fullPath, append ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 16384);
        }
    }
}

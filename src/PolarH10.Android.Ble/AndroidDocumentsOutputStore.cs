using Android.Content;
using Android.OS;
using Android.Provider;
using PolarH10.Protocol;
using AndroidEnv = Android.OS.Environment;
using AndroidUri = Android.Net.Uri;

namespace PolarH10.Android.Ble;

/// <summary>
/// Writes Polar session files and diagnostic logs either to a user-chosen Storage Access Framework (SAF)
/// folder tree URI or to Android's default public Documents/PolarLogs/ directory via MediaStore
/// (so Syncthing and USB MTP work out of the box with zero dangerous storage permissions).
/// </summary>
public sealed class AndroidDocumentsOutputStore : ISessionOutputStore
{
    public const string RelativeSubFolder = "PolarLogs";

    private readonly Context _context;
    private readonly AndroidUri? _customTreeUri;

    public AndroidDocumentsOutputStore(Context context, string? customTreeUriString = null)
    {
        _context = context.ApplicationContext ?? context;
        if (!string.IsNullOrWhiteSpace(customTreeUriString))
        {
            try { _customTreeUri = AndroidUri.Parse(customTreeUriString); }
            catch { _customTreeUri = null; }
        }
    }

    public string DisplayDirectory => _customTreeUri is not null
        ? FormatTreeUriDisplayPath(_customTreeUri)
        : $"Documents/{RelativeSubFolder}/";

    public static string FormatTreeUriDisplayPath(AndroidUri treeUri)
    {
        try
        {
            var docId = DocumentsContract.GetTreeDocumentId(treeUri);
            if (!string.IsNullOrWhiteSpace(docId))
            {
                var colon = docId.IndexOf(':');
                var path = colon >= 0 && colon + 1 < docId.Length ? docId[(colon + 1)..] : docId;
                path = path.Trim('/');
                return string.IsNullOrEmpty(path) ? "Internal Storage/" : $"{path}/";
            }
        }
        catch
        {
            // Fall back to URI last path segment
        }

        return treeUri.LastPathSegment ?? treeUri.ToString() ?? $"Documents/{RelativeSubFolder}/";
    }

    public Stream OpenNewFile(string fileName)
    {
        if (_customTreeUri is not null)
        {
            var safStream = TryOpenSafTreeStream(_customTreeUri, fileName, append: false);
            if (safStream is not null)
                return safStream;
        }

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
        if (_customTreeUri is not null)
        {
            var safStream = TryOpenSafTreeStream(_customTreeUri, fileName, append: true);
            if (safStream is not null)
                return safStream;
        }

        if (OperatingSystem.IsAndroidVersionAtLeast(29))
        {
            var stream = TryOpenMediaStoreStream(fileName, append: true);
            if (stream is not null)
                return stream;
        }

        return OpenDirectFallback(fileName, append: true);
    }

    private Stream? TryOpenSafTreeStream(AndroidUri treeUri, string fileName, bool append)
    {
        try
        {
            var resolver = _context.ContentResolver;
            if (resolver is null)
                return null;

            var treeDocId = DocumentsContract.GetTreeDocumentId(treeUri);
            if (string.IsNullOrWhiteSpace(treeDocId))
                return null;

            var parentDocUri = DocumentsContract.BuildDocumentUriUsingTree(treeUri, treeDocId);
            if (parentDocUri is null)
                return null;

            AndroidUri? fileUri = null;
            if (append)
                fileUri = FindExistingSafChildUri(resolver, treeUri, treeDocId, fileName);

            fileUri ??= DocumentsContract.CreateDocument(resolver, parentDocUri, "text/plain", fileName);
            if (fileUri is null)
                return null;

            return resolver.OpenOutputStream(fileUri, append ? "wa" : "wt");
        }
        catch
        {
            return null;
        }
    }

    private static AndroidUri? FindExistingSafChildUri(
        ContentResolver resolver,
        AndroidUri treeUri,
        string parentDocId,
        string fileName)
    {
        var childrenUri = DocumentsContract.BuildChildDocumentsUriUsingTree(treeUri, parentDocId);
        if (childrenUri is null)
            return null;

        string[] projection =
        [
            DocumentsContract.Document.ColumnDocumentId,
            DocumentsContract.Document.ColumnDisplayName,
        ];

        using var cursor = resolver.Query(childrenUri, projection, null, null, null);
        if (cursor is null)
            return null;

        var idIdx = cursor.GetColumnIndex(DocumentsContract.Document.ColumnDocumentId);
        var nameIdx = cursor.GetColumnIndex(DocumentsContract.Document.ColumnDisplayName);
        if (idIdx < 0 || nameIdx < 0)
            return null;

        while (cursor.MoveToNext())
        {
            var name = cursor.GetString(nameIdx);
            if (string.Equals(name, fileName, StringComparison.OrdinalIgnoreCase))
            {
                var docId = cursor.GetString(idIdx);
                if (!string.IsNullOrWhiteSpace(docId))
                    return DocumentsContract.BuildDocumentUriUsingTree(treeUri, docId);
            }
        }

        return null;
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

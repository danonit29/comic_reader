using System;
using System.IO;
using System.Linq;
using Android.App;
using Android.Content;
using Android.OS;
using Android.Provider;
using AndroidX.Core.Content;
using NetUri = Android.Net.Uri;
using AndroidEnv = Android.OS.Environment;

namespace ComicReader.Android.Services
{
    /// <summary>
    /// Handles Android storage permissions (All Files Access on Android 11+) and resolves
    /// SAF content:// URIs into direct physical filesystem paths so folders and large archives
    /// can be read without slow content-provider copying.
    /// </summary>
    public static class AndroidStorageHelper
    {
        public static bool HasFullStorageAccess(Context context)
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
            {
                return AndroidEnv.IsExternalStorageManager;
            }

            if (Build.VERSION.SdkInt >= BuildVersionCodes.M)
            {
                return ContextCompat.CheckSelfPermission(context, global::Android.Manifest.Permission.ReadExternalStorage)
                    == global::Android.Content.PM.Permission.Granted;
            }

            return true;
        }

        public static string? ResolveContentUriToLocalPath(Context context, string uriString)
        {
            if (string.IsNullOrWhiteSpace(uriString))
            {
                return null;
            }

            try
            {
                NetUri? uri = NetUri.Parse(uriString);
                if (uri is null)
                {
                    return null;
                }

                if (string.Equals(uri.Scheme, "file", StringComparison.OrdinalIgnoreCase))
                {
                    return ValidateReadablePath(uri.Path);
                }

                if (!string.Equals(uri.Scheme, "content", StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }

                string? authority = uri.Authority;

                // Handle Document URIs (e.g., single file or file inside tree)
                if (DocumentsContract.IsDocumentUri(context, uri))
                {
                    string? docId = DocumentsContract.GetDocumentId(uri);
                    string? resolved = ResolveByAuthorityAndDocId(context, uri, authority, docId);
                    if (!string.IsNullOrWhiteSpace(resolved))
                    {
                        return resolved;
                    }
                }

                // Handle Tree URIs (e.g., OpenFolderPickerAsync)
                if (Build.VERSION.SdkInt >= BuildVersionCodes.Lollipop && DocumentsContract.IsTreeUri(uri))
                {
                    string? treeDocId = DocumentsContract.GetTreeDocumentId(uri);
                    string? resolved = ResolveByAuthorityAndDocId(context, uri, authority, treeDocId);
                    if (!string.IsNullOrWhiteSpace(resolved))
                    {
                        return resolved;
                    }
                }

                // Fallback: query MediaStore _data column
                return ValidateReadablePath(QueryDataColumn(context, uri, null, null));
            }
            catch
            {
                return null;
            }
        }

        private static string? ResolveByAuthorityAndDocId(Context context, NetUri uri, string? authority, string? docId)
        {
            if (string.IsNullOrWhiteSpace(docId))
            {
                return null;
            }

            if (string.Equals(authority, "com.android.externalstorage.documents", StringComparison.OrdinalIgnoreCase))
            {
                int colon = docId.IndexOf(':');
                string volume = colon >= 0 ? docId[..colon] : docId;
                string rel = colon >= 0 && colon + 1 < docId.Length ? docId[(colon + 1)..] : string.Empty;
                rel = rel.TrimStart('/');

                if (string.Equals(volume, "primary", StringComparison.OrdinalIgnoreCase))
                {
                    string root = AndroidEnv.ExternalStorageDirectory?.AbsolutePath ?? "/storage/emulated/0";
                    string path = string.IsNullOrEmpty(rel) ? root : Path.Combine(root, rel);
                    return ValidateReadablePath(path);
                }

                if (string.Equals(volume, "home", StringComparison.OrdinalIgnoreCase))
                {
                    string root = Path.Combine(AndroidEnv.ExternalStorageDirectory?.AbsolutePath ?? "/storage/emulated/0", "Documents");
                    string path = string.IsNullOrEmpty(rel) ? root : Path.Combine(root, rel);
                    return ValidateReadablePath(path);
                }

                // Secondary SD card / OTG storage (/storage/<UUID>/<rel>)
                string sdPath = string.IsNullOrEmpty(rel)
                    ? Path.Combine("/storage", volume)
                    : Path.Combine("/storage", volume, rel);
                return ValidateReadablePath(sdPath);
            }

            if (string.Equals(authority, "com.android.providers.downloads.documents", StringComparison.OrdinalIgnoreCase))
            {
                if (docId.StartsWith("raw:", StringComparison.OrdinalIgnoreCase))
                {
                    return ValidateReadablePath(docId[4..]);
                }

                if (long.TryParse(docId, out long id))
                {
                    NetUri? contentUri = ContentUris.WithAppendedId(NetUri.Parse("content://downloads/public_downloads")!, id);
                    if (contentUri is not null)
                    {
                        string? dataPath = ValidateReadablePath(QueryDataColumn(context, contentUri, null, null));
                        if (!string.IsNullOrWhiteSpace(dataPath))
                        {
                            return dataPath;
                        }
                    }
                }

                return ValidateReadablePath(QueryDataColumn(context, uri, null, null));
            }

            if (string.Equals(authority, "com.android.providers.media.documents", StringComparison.OrdinalIgnoreCase))
            {
                int colon = docId.IndexOf(':');
                if (colon > 0 && colon + 1 < docId.Length)
                {
                    string id = docId[(colon + 1)..];
                    NetUri? externalUri = MediaStore.Files.GetContentUri("external");
                    if (externalUri is not null)
                    {
                        return ValidateReadablePath(QueryDataColumn(context, externalUri, "_id=?", new[] { id }));
                    }
                }
            }

            return null;
        }

        private static string? QueryDataColumn(Context context, NetUri uri, string? selection, string[]? selectionArgs)
        {
            const string column = "_data";
            try
            {
                using var cursor = context.ContentResolver?.Query(uri, new[] { column }, selection, selectionArgs, null);
                if (cursor is not null && cursor.MoveToFirst())
                {
                    int index = cursor.GetColumnIndex(column);
                    if (index >= 0)
                    {
                        return cursor.GetString(index);
                    }
                }
            }
            catch
            {
                // Ignored — provider may not expose _data column.
            }
            return null;
        }

        private static string? ValidateReadablePath(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return null;
            }

            try
            {
                if (File.Exists(candidate))
                {
                    using FileStream fs = File.OpenRead(candidate);
                    return candidate;
                }

                if (Directory.Exists(candidate))
                {
                    _ = Directory.EnumerateFileSystemEntries(candidate).Take(1).Count();
                    return candidate;
                }
            }
            catch
            {
                // Path exists on disk but app lacks read permission.
            }

            return null;
        }
    }
}

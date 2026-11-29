using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using ComicReader.Helpers;
using ComicReader.Models;
using ComicReader.Services.Interfaces;

namespace ComicReader.Services
{
    /// <summary>
    /// Provides cross-platform StorageProvider file/folder pickers, format detection, and cover caching.
    /// </summary>
    public sealed class FileService : IFileService
    {
        private static readonly FilePickerFileType ComicFileType = new("Comic Files")
        {
            Patterns = AppConstants.SupportedComicExtensions,
            MimeTypes = new[]
            {
                "application/pdf",
                "application/zip",
                "application/x-zip-compressed",
                "application/x-cbz",
                "application/vnd.comicbook+zip",
                "application/octet-stream"
            }
        };

        private static readonly FilePickerFileType ImageFileType = new("Image Files")
        {
            Patterns = AppConstants.SupportedImagePatterns,
            MimeTypes = new[] { "image/*" }
        };

        private readonly Func<TopLevel?>? _topLevelProvider;

        /// <inheritdoc />
        public event Action<string>? ImportProgressChanged;

        /// <summary>
        /// Initializes a new instance of the <see cref="FileService"/> class.
        /// </summary>
        public FileService(Func<TopLevel?>? topLevelProvider = null)
        {
            _topLevelProvider = topLevelProvider;
        }

        /// <inheritdoc />
        public async Task<IReadOnlyList<string>> PickComicFilesAsync()
        {
            if (OperatingSystem.IsAndroid() && App.EnsureAndroidStoragePermissionAsync is not null)
            {
                await App.EnsureAndroidStoragePermissionAsync();
            }

            IStorageProvider? storageProvider = await GetStorageProviderAsync();
            if (storageProvider is null || !storageProvider.CanOpen)
            {
                return Array.Empty<string>();
            }

            IReadOnlyList<IStorageFile> files = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Import Comics",
                AllowMultiple = true,
                FileTypeFilter = OperatingSystem.IsAndroid()
                    ? new[] { FilePickerFileTypes.All }
                    : new[] { ComicFileType }
            });

            if (files.Count == 0)
            {
                return Array.Empty<string>();
            }

            var resolvedPaths = new List<string>(files.Count);
            foreach (IStorageFile file in files)
            {
                string displayName = string.IsNullOrWhiteSpace(file.Name) ? "comic" : file.Name;
                ImportProgressChanged?.Invoke(OperatingSystem.IsAndroid()
                    ? $"Đang import comic '{displayName}'..."
                    : $"Importing {displayName}...");

                string? localPath = await ResolveLocalFilePathAsync(file, "ImportedComics");
                if (!string.IsNullOrWhiteSpace(localPath))
                {
                    resolvedPaths.Add(localPath);
                }
            }

            return resolvedPaths;
        }

        /// <inheritdoc />
        public async Task<string?> PickFolderAsync()
        {
            if (OperatingSystem.IsAndroid() && App.EnsureAndroidStoragePermissionAsync is not null)
            {
                await App.EnsureAndroidStoragePermissionAsync();
            }

            IStorageProvider? storageProvider = await GetStorageProviderAsync();
            if (storageProvider is null || !storageProvider.CanPickFolder)
            {
                return null;
            }

            IReadOnlyList<IStorageFolder> folders = await storageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = "Import Comic Folder",
                AllowMultiple = false
            });

            IStorageFolder? picked = folders.FirstOrDefault();
            if (picked is null)
            {
                return null;
            }

            string displayName = string.IsNullOrWhiteSpace(picked.Name) ? "folder" : picked.Name;
            ImportProgressChanged?.Invoke(OperatingSystem.IsAndroid()
                ? $"Đang import folder '{displayName}'..."
                : $"Importing folder '{displayName}'...");

            return await ResolveLocalFolderPathAsync(picked);
        }

        /// <inheritdoc />
        public IReadOnlyList<string> GetComicFilesInFolder(string folderPath)
        {
            if (!Directory.Exists(folderPath))
            {
                return Array.Empty<string>();
            }

            var comparer = new NaturalStringComparer();
            return Directory.EnumerateFiles(folderPath, "*.*", SearchOption.TopDirectoryOnly)
                .Where(file => DetectFormat(file) != ComicFormat.Unknown)
                .OrderBy(file => file, comparer)
                .ToList();
        }

        /// <inheritdoc />
        public async Task<string?> PickImageFileAsync()
        {
            IStorageProvider? storageProvider = await GetStorageProviderAsync();
            if (storageProvider is null || !storageProvider.CanOpen)
            {
                return null;
            }

            IReadOnlyList<IStorageFile> files = await storageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Select Thumbnail Image",
                AllowMultiple = false,
                FileTypeFilter = OperatingSystem.IsAndroid()
                    ? new[] { FilePickerFileTypes.ImageAll }
                    : new[] { ImageFileType }
            });

            IStorageFile? picked = files.FirstOrDefault();
            return picked is null
                ? null
                : await ResolveLocalFilePathAsync(picked, "ImportedThumbnails");
        }

        /// <inheritdoc />
        public ComicFormat DetectFormat(string filePath)
        {
            if (string.IsNullOrWhiteSpace(filePath))
            {
                return ComicFormat.Unknown;
            }

            string extension = Path.GetExtension(filePath);

            if (extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            {
                return ComicFormat.Pdf;
            }

            if (extension.Equals(".cbz", StringComparison.OrdinalIgnoreCase))
            {
                return ComicFormat.Cbz;
            }

            if (extension.Equals(".zip", StringComparison.OrdinalIgnoreCase))
            {
                return ComicFormat.Zip;
            }

            // Fallback: Sniff file magic bytes in case Android SAF stripped the file extension
            return DetectFormatFromMagicBytes(filePath);
        }

        private static ComicFormat DetectFormatFromMagicBytes(string filePath)
        {
            try
            {
                if (!File.Exists(filePath)) return ComicFormat.Unknown;
                Span<byte> header = stackalloc byte[8];
                using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                int read = fs.Read(header);
                if (read < 4) return ComicFormat.Unknown;

                // ZIP / CBZ magic header: PK\x03\x04 or PK\x05\x06 or PK\x07\x08
                if (header[0] == 0x50 && header[1] == 0x4B &&
                    ((header[2] == 0x03 && header[3] == 0x04) ||
                     (header[2] == 0x05 && header[3] == 0x06) ||
                     (header[2] == 0x07 && header[3] == 0x08)))
                {
                    return ComicFormat.Zip;
                }

                // PDF magic header: %PDF
                if (header[0] == 0x25 && header[1] == 0x50 && header[2] == 0x44 && header[3] == 0x46)
                {
                    return ComicFormat.Pdf;
                }
            }
            catch
            {
                // Ignore read errors
            }

            return ComicFormat.Unknown;
        }

        /// <inheritdoc />
        public async Task<string> SaveCoverImageAsync(string comicId, Bitmap coverImage)
        {
            Directory.CreateDirectory(AppConstants.CoversDirectory);
            string outputPath = Path.Combine(AppConstants.CoversDirectory, $"{comicId}.png");

            await Task.Run(() =>
            {
                using var fileStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
                coverImage.Save(fileStream);
            });

            return outputPath;
        }

        /// <inheritdoc />
        public async Task<string> SaveCustomThumbnailBitmapAsync(string comicId, Bitmap coverImage)
        {
            Directory.CreateDirectory(AppConstants.CoversDirectory);
            string outputPath = Path.Combine(
                AppConstants.CoversDirectory,
                $"{comicId}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.png");

            await Task.Run(() =>
            {
                using var fileStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.None);
                coverImage.Save(fileStream);
            });

            return outputPath;
        }

        /// <inheritdoc />
        public async Task<string> SaveCustomThumbnailAsync(string comicId, string sourceImagePath)
        {
            Directory.CreateDirectory(AppConstants.CoversDirectory);
            string extension = Path.GetExtension(sourceImagePath);
            string uniqueName = $"{comicId}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}{extension}";
            string outputPath = Path.Combine(AppConstants.CoversDirectory, uniqueName);

            await Task.Run(() => File.Copy(sourceImagePath, outputPath, overwrite: true));
            return outputPath;
        }

        private async Task<IStorageProvider?> GetStorageProviderAsync()
        {
            return await Dispatcher.UIThread.InvokeAsync(() =>
            {
                TopLevel? topLevel = _topLevelProvider?.Invoke();
                if (topLevel is null)
                {
                    if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop &&
                        desktop.MainWindow is { } mainWindow)
                    {
                        topLevel = TopLevel.GetTopLevel(mainWindow);
                    }
                    else if (Application.Current?.ApplicationLifetime is ISingleViewApplicationLifetime singleView &&
                        singleView.MainView is { } mainView)
                    {
                        topLevel = TopLevel.GetTopLevel(mainView);
                    }
                }

                return topLevel?.StorageProvider;
            });
        }

        private async Task<string?> ResolveLocalFilePathAsync(IStorageFile file, string cacheSubfolder)
        {
            string? localPath = file.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(localPath) && File.Exists(localPath))
            {
                return localPath;
            }

            if (OperatingSystem.IsAndroid() && file.Path is not null)
            {
                string? directPath = App.ResolveAndroidUriToLocalPath?.Invoke(file.Path.ToString());
                if (!string.IsNullOrWhiteSpace(directPath) && File.Exists(directPath))
                {
                    return directPath;
                }
            }

            string fileName = SanitizeFileName(file.Name);
            if (string.IsNullOrWhiteSpace(fileName))
            {
                fileName = $"comic_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            }

            string uriKey = file.Path?.ToString() ?? fileName;
            string destFolder = Path.Combine(AppConstants.AppDataDirectory, cacheSubfolder, ComputeShortHash(uriKey));
            Directory.CreateDirectory(destFolder);
            string destPath = Path.Combine(destFolder, fileName);

            await CopyStorageFileToPathAsync(file, destPath);
            if (!File.Exists(destPath))
            {
                return null;
            }

            // Ensure extension exists if SAF provider stripped it so readers recognize format
            if (string.IsNullOrWhiteSpace(Path.GetExtension(destPath)))
            {
                ComicFormat detected = DetectFormatFromMagicBytes(destPath);
                string? extToAppend = detected switch
                {
                    ComicFormat.Zip => ".zip",
                    ComicFormat.Cbz => ".cbz",
                    ComicFormat.Pdf => ".pdf",
                    _ => null
                };

                if (extToAppend is not null)
                {
                    string renamedPath = destPath + extToAppend;
                    File.Move(destPath, renamedPath, overwrite: true);
                    destPath = renamedPath;
                }
            }

            return destPath;
        }

        private async Task<string?> ResolveLocalFolderPathAsync(IStorageFolder folder)
        {
            string? localPath = folder.TryGetLocalPath();
            if (!string.IsNullOrWhiteSpace(localPath) && Directory.Exists(localPath))
            {
                return localPath;
            }

            if (OperatingSystem.IsAndroid() && folder.Path is not null)
            {
                string? directPath = App.ResolveAndroidUriToLocalPath?.Invoke(folder.Path.ToString());
                if (!string.IsNullOrWhiteSpace(directPath) && Directory.Exists(directPath))
                {
                    return directPath;
                }
            }

            string folderName = SanitizeFileName(folder.Name);
            if (string.IsNullOrWhiteSpace(folderName))
            {
                folderName = "ImportedFolder";
            }

            string uriKey = folder.Path?.ToString() ?? folderName;
            string destRoot = Path.Combine(
                AppConstants.AppDataDirectory,
                "ImportedFolders",
                ComputeShortHash(uriKey),
                folderName);
            Directory.CreateDirectory(destRoot);

            int copiedCount = 0;
            await CopyStorageFolderRecursiveAsync(folder, destRoot, folderName, () =>
            {
                copiedCount++;
                if (copiedCount == 1 || copiedCount % 5 == 0)
                {
                    ImportProgressChanged?.Invoke(OperatingSystem.IsAndroid()
                        ? $"Đang import folder '{folderName}': {copiedCount} tệp..."
                        : $"Importing folder '{folderName}': {copiedCount} file(s)...");
                }
            });
            return destRoot;
        }

        private async Task CopyStorageFolderRecursiveAsync(
            IStorageFolder sourceFolder,
            string destinationDir,
            string rootFolderName,
            Action onFileCopied)
        {
            Directory.CreateDirectory(destinationDir);

            await foreach (IStorageItem item in sourceFolder.GetItemsAsync())
            {
                if (item is IStorageFolder subFolder)
                {
                    string subName = SanitizeFileName(subFolder.Name);
                    if (!string.IsNullOrWhiteSpace(subName))
                    {
                        await CopyStorageFolderRecursiveAsync(
                            subFolder,
                            Path.Combine(destinationDir, subName),
                            rootFolderName,
                            onFileCopied);
                    }
                }
                else if (item is IStorageFile subFile)
                {
                    string fileName = SanitizeFileName(subFile.Name);
                    if (string.IsNullOrWhiteSpace(fileName))
                    {
                        continue;
                    }

                    string destFile = Path.Combine(destinationDir, fileName);
                    if (!IsSupportedFolderItemExtension(fileName))
                    {
                        continue;
                    }

                    if (!File.Exists(destFile))
                    {
                        await CopyStorageFileToPathAsync(subFile, destFile);
                        if (File.Exists(destFile))
                        {
                            onFileCopied();
                        }
                    }
                }
            }
        }

        private static async Task CopyStorageFileToPathAsync(IStorageFile sourceFile, string destinationPath)
        {
            try
            {
                await using Stream src = await sourceFile.OpenReadAsync();
                string tempPath = $"{destinationPath}.tmp";
                await using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    await src.CopyToAsync(dst);
                }

                File.Move(tempPath, destinationPath, overwrite: true);
            }
            catch
            {
                // Ignore transient or unreadable provider entries.
            }
        }

        private static bool IsSupportedFolderItemExtension(string fileName)
        {
            string ext = Path.GetExtension(fileName);
            return AppConstants.SupportedImageExtensions.Contains(ext)
                || AppConstants.SupportedArchiveExtensions.Contains(ext)
                || ext.Equals(".pdf", StringComparison.OrdinalIgnoreCase);
        }

        private static string SanitizeFileName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            char[] invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(name.Length);
            foreach (char c in name.Trim())
            {
                sb.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
            }
            return sb.ToString();
        }

        private static string ComputeShortHash(string value)
        {
            byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
            return Convert.ToHexString(hash.AsSpan(0, 4)).ToLowerInvariant();
        }
    }
}

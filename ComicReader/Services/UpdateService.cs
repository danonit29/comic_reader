using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace ComicReader.Services
{
    public sealed class AppReleaseInfo
    {
        public string VersionTag { get; init; } = string.Empty;
        public Version Version { get; init; } = new(1, 0, 0);
        public string ReleaseName { get; init; } = string.Empty;
        public string Changelog { get; init; } = string.Empty;
        public DateTimeOffset PublishedAt { get; init; }
        public string ApkDownloadUrl { get; init; } = string.Empty;
        public string ApkFileName { get; init; } = string.Empty;
        public long ApkSizeBytes { get; init; }
    }

    public sealed class UpdateCheckResult
    {
        public bool IsSuccess { get; init; }
        public bool HasUpdate { get; init; }
        public Version CurrentVersion { get; init; } = new(1, 0, 0);
        public AppReleaseInfo? LatestRelease { get; init; }
        public string? ErrorMessage { get; init; }
    }

    /// <summary>
    /// Checks GitHub Releases for official stable releases (^v\d+\.\d+(?:\.\d+)?$ tag,
    /// non-draft, non-prerelease, with platform asset .apk/.exe/.zip) and downloads updates with progress.
    /// </summary>
    public sealed partial class UpdateService
    {
        private const string ReleasesApiUrl = "https://api.github.com/repos/danonit29/comic_reader/releases?per_page=15";

        private static readonly HttpClient Http = CreateHttpClient();

        private enum SectionScope
        {
            Neutral,
            Android,
            Desktop,
            Shared
        }

        [GeneratedRegex(@"^v(\d+)\.(\d+)(?:\.(\d+))?$", RegexOptions.CultureInvariant)]
        private static partial Regex OfficialVersionTagRegex();

        [GeneratedRegex(@"^\s*(?:[-*•+]|\d+[\.\)])\s+(.*)$", RegexOptions.CultureInvariant)]
        private static partial Regex BulletLineRegex();

        [GeneratedRegex(@"^\s*(?:[-*_]{3,}|={3,})\s*$", RegexOptions.CultureInvariant)]
        private static partial Regex DividerLineRegex();

        [GeneratedRegex(@"^[\[\(]([^\]\)]{1,30})[\]\)]\s*[:\-–]?\s*", RegexOptions.CultureInvariant)]
        private static partial Regex LeadingBracketTagRegex();

        [GeneratedRegex(@"\s*[\[\(]([^\]\)]{1,30})[\]\)]\s*$", RegexOptions.CultureInvariant)]
        private static partial Regex TrailingBracketTagRegex();

        [GeneratedRegex(@"https?://\S+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
        private static partial Regex UrlRegex();

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(30)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("ComicReader-Updater/1.0");
            client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
            return client;
        }

        public static Version ParseVersionString(string? versionText)
        {
            if (string.IsNullOrWhiteSpace(versionText))
            {
                return new Version(1, 0, 0);
            }

            string trimmed = versionText.Trim().TrimStart('v', 'V');
            int dashIdx = trimmed.IndexOf('-');
            if (dashIdx > 0)
            {
                trimmed = trimmed[..dashIdx];
            }

            if (Version.TryParse(trimmed, out Version? parsed))
            {
                return new Version(
                    Math.Max(0, parsed.Major),
                    Math.Max(0, parsed.Minor),
                    Math.Max(0, parsed.Build));
            }

            return new Version(1, 0, 0);
        }

        /// <summary>
        /// Parses GitHub Releases JSON using reflection-free JsonDocument (AOT/trimming-safe)
        /// and returns the highest valid official release for the current OS platform.
        /// </summary>
        public static AppReleaseInfo? ParseLatestOfficialRelease(string releasesJson)
            => ParseLatestOfficialRelease(releasesJson, forAndroid: null);

        /// <summary>
        /// Parses GitHub Releases JSON and returns the highest valid official release
        /// targeting Android (.apk) or Desktop Windows (.exe or Windows .zip).
        /// </summary>
        public static AppReleaseInfo? ParseLatestOfficialRelease(string releasesJson, bool? forAndroid)
        {
            if (string.IsNullOrWhiteSpace(releasesJson))
            {
                return null;
            }

            bool targetAndroid = forAndroid ?? OperatingSystem.IsAndroid();

            using JsonDocument doc = JsonDocument.Parse(releasesJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            AppReleaseInfo? bestRelease = null;

            foreach (JsonElement releaseEl in doc.RootElement.EnumerateArray())
            {
                bool isDraft = releaseEl.TryGetProperty("draft", out JsonElement draftEl) && draftEl.ValueKind == JsonValueKind.True;
                bool isPrerelease = releaseEl.TryGetProperty("prerelease", out JsonElement preEl) && preEl.ValueKind == JsonValueKind.True;
                if (isDraft || isPrerelease)
                {
                    continue;
                }

                string? tagName = releaseEl.TryGetProperty("tag_name", out JsonElement tagEl) && tagEl.ValueKind == JsonValueKind.String
                    ? tagEl.GetString()?.Trim()
                    : null;
                if (string.IsNullOrWhiteSpace(tagName))
                {
                    continue;
                }

                // Accept official stable tags starting with 'v' and 2 or 3 numbers (e.g., v1.2.0 or v2.0).
                // Ignores beta, alpha, rc, test tags or tags without 'v'.
                Match match = OfficialVersionTagRegex().Match(tagName);
                if (!match.Success ||
                    !int.TryParse(match.Groups[1].Value, out int major) ||
                    !int.TryParse(match.Groups[2].Value, out int minor))
                {
                    continue;
                }

                int patch = 0;
                if (match.Groups[3].Success && !int.TryParse(match.Groups[3].Value, out patch))
                {
                    continue;
                }

                var version = new Version(major, minor, patch);

                if (!releaseEl.TryGetProperty("assets", out JsonElement assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                (string? assetUrl, string? assetName, long assetSize) = SelectReleaseAsset(assetsEl, targetAndroid);
                if (string.IsNullOrWhiteSpace(assetUrl) || string.IsNullOrWhiteSpace(assetName))
                {
                    continue;
                }

                if (bestRelease is null || version > bestRelease.Version)
                {
                    string releaseName = releaseEl.TryGetProperty("name", out JsonElement rNameEl) && rNameEl.ValueKind == JsonValueKind.String
                        ? rNameEl.GetString() ?? tagName
                        : tagName;
                    string rawBody = releaseEl.TryGetProperty("body", out JsonElement bodyEl) && bodyEl.ValueKind == JsonValueKind.String
                        ? bodyEl.GetString() ?? string.Empty
                        : string.Empty;
                    string changelog = ExtractPlatformChangelog(rawBody, targetAndroid);
                    DateTimeOffset publishedAt = releaseEl.TryGetProperty("published_at", out JsonElement pubEl) &&
                                                 pubEl.ValueKind == JsonValueKind.String &&
                                                 DateTimeOffset.TryParse(pubEl.GetString(), out DateTimeOffset dt)
                        ? dt
                        : DateTimeOffset.MinValue;

                    bestRelease = new AppReleaseInfo
                    {
                        VersionTag = tagName,
                        Version = version,
                        ReleaseName = string.IsNullOrWhiteSpace(releaseName) ? tagName : releaseName,
                        Changelog = changelog,
                        PublishedAt = publishedAt,
                        ApkDownloadUrl = assetUrl,
                        ApkFileName = assetName,
                        ApkSizeBytes = assetSize
                    };
                }
            }

            return bestRelease;
        }

        private static (string? Url, string? Name, long Size) SelectReleaseAsset(JsonElement assetsEl, bool targetAndroid)
        {
            string? fallbackZipUrl = null;
            string? fallbackZipName = null;
            long fallbackZipSize = 0;

            foreach (JsonElement assetEl in assetsEl.EnumerateArray())
            {
                string? name = assetEl.TryGetProperty("name", out JsonElement nameEl) && nameEl.ValueKind == JsonValueKind.String
                    ? nameEl.GetString()
                    : null;
                string? url = assetEl.TryGetProperty("browser_download_url", out JsonElement urlEl) && urlEl.ValueKind == JsonValueKind.String
                    ? urlEl.GetString()
                    : null;

                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                {
                    continue;
                }

                long size = assetEl.TryGetProperty("size", out JsonElement sizeEl) && sizeEl.TryGetInt64(out long s) ? s : 0;

                if (targetAndroid)
                {
                    if (name.EndsWith(".apk", StringComparison.OrdinalIgnoreCase))
                    {
                        return (url, name, size);
                    }
                    continue;
                }

                // Desktop Windows: prefer standalone .exe directly
                if (name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    return (url, name, size);
                }

                // Fallback to Windows .zip package if no direct .exe is attached
                if (fallbackZipUrl is null && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                {
                    string lower = name.ToLowerInvariant();
                    if (!lower.Contains("mac", StringComparison.Ordinal) &&
                        !lower.Contains("osx", StringComparison.Ordinal) &&
                        !lower.Contains("linux", StringComparison.Ordinal) &&
                        !lower.Contains("android", StringComparison.Ordinal))
                    {
                        fallbackZipUrl = url;
                        fallbackZipName = name;
                        fallbackZipSize = size;
                    }
                }
            }

            return (fallbackZipUrl, fallbackZipName, fallbackZipSize);
        }

        public async Task<UpdateCheckResult> CheckForUpdateAsync(Version currentVersion, CancellationToken ct = default)
        {
            try
            {
                using HttpResponseMessage response = await Http.GetAsync(ReleasesApiUrl, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return new UpdateCheckResult
                    {
                        IsSuccess = false,
                        CurrentVersion = currentVersion,
                        ErrorMessage = $"Không thể kiểm tra cập nhật (HTTP {(int)response.StatusCode})."
                    };
                }

                string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                AppReleaseInfo? latest = ParseLatestOfficialRelease(json);

                bool hasUpdate = latest is not null && latest.Version > currentVersion;
                return new UpdateCheckResult
                {
                    IsSuccess = true,
                    HasUpdate = hasUpdate,
                    CurrentVersion = currentVersion,
                    LatestRelease = latest
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new UpdateCheckResult
                {
                    IsSuccess = false,
                    CurrentVersion = currentVersion,
                    ErrorMessage = $"Lỗi kết nối mạng: {ex.Message}"
                };
            }
        }

        public Task<string> DownloadApkAsync(
            string downloadUrl,
            string fileName,
            IProgress<(long BytesDownloaded, long TotalBytes)>? progress = null,
            CancellationToken ct = default)
            => DownloadUpdateAsync(downloadUrl, fileName, progress, ct);

        public async Task<string> DownloadUpdateAsync(
            string downloadUrl,
            string fileName,
            IProgress<(long BytesDownloaded, long TotalBytes)>? progress = null,
            CancellationToken ct = default)
        {
            string updateDir = !string.IsNullOrWhiteSpace(App.AndroidCacheDirectory)
                ? Path.Combine(App.AndroidCacheDirectory, "apk_updates")
                : Path.Combine(Path.GetTempPath(), "ComicReaderUpdate");
            Directory.CreateDirectory(updateDir);

            // Clean older update files to keep storage clean
            foreach (string oldFile in Directory.EnumerateFiles(updateDir, "*"))
            {
                try { File.Delete(oldFile); } catch { }
            }

            string defaultName = OperatingSystem.IsAndroid() ? "update.apk" : "ComicReader.exe";
            string safeFileName = string.IsNullOrWhiteSpace(fileName) ? defaultName : Path.GetFileName(fileName);
            string finalPath = Path.Combine(updateDir, safeFileName);
            string tempPath = finalPath + ".tmp";

            using HttpResponseMessage response = await Http.GetAsync(
                downloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            try
            {
                long totalBytes = response.Content.Headers.ContentLength ?? 0L;
                await using Stream src = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using (var dst = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    byte[] buffer = new byte[65536];
                    long totalRead = 0;
                    long lastReported = 0;
                    int bytesRead;

                    while ((bytesRead = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buffer.AsMemory(0, bytesRead), ct).ConfigureAwait(false);
                        totalRead += bytesRead;

                        if (progress is not null && (totalRead - lastReported >= 131072 || (totalBytes > 0 && totalRead >= totalBytes)))
                        {
                            lastReported = totalRead;
                            progress.Report((totalRead, totalBytes));
                        }
                    }

                    progress?.Report((totalRead, totalBytes));
                }

                File.Move(tempPath, finalPath, overwrite: true);
                return finalPath;
            }
            catch
            {
                try
                {
                    if (File.Exists(tempPath)) File.Delete(tempPath);
                }
                catch
                {
                    // Ignore cleanup failures
                }
                throw;
            }
        }

        /// <summary>
        /// Intelligently extracts Android &amp; shared changelog sections from mixed GitHub Release notes.
        /// </summary>
        public static string ExtractAndroidChangelog(string? fullBody)
            => ExtractPlatformChangelog(fullBody, targetIsAndroid: true);

        /// <summary>
        /// Intelligently extracts Desktop (Windows) &amp; shared changelog sections from mixed GitHub Release notes.
        /// </summary>
        public static string ExtractDesktopChangelog(string? fullBody)
            => ExtractPlatformChangelog(fullBody, targetIsAndroid: false);

        /// <summary>
        /// Unified bidirectional changelog filter that isolates target-platform &amp; shared notes
        /// from mixed GitHub Release notes (arbitrary order, missing '#' headings, nested bullets,
        /// inline English/Vietnamese tags, code blocks, and dividers).
        /// </summary>
        public static string ExtractPlatformChangelog(string? fullBody, bool targetIsAndroid)
        {
            if (string.IsNullOrWhiteSpace(fullBody))
            {
                return "Cải thiện hiệu năng và sửa lỗi.";
            }

            SectionScope targetScope = targetIsAndroid ? SectionScope.Android : SectionScope.Desktop;
            SectionScope excludedScope = targetIsAndroid ? SectionScope.Desktop : SectionScope.Android;

            string[] rawLines = fullBody.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
            var keptLines = new List<string>(rawLines.Length);

            bool insideCodeBlock = false;
            SectionScope currentSection = SectionScope.Neutral;
            int? bulletParentIndent = null;
            SectionScope bulletParentScope = SectionScope.Neutral;
            bool sawAnyExcludedScope = false;

            foreach (string line in rawLines)
            {
                string trimmedStart = line.TrimStart();
                if (trimmedStart.StartsWith("```", StringComparison.Ordinal))
                {
                    insideCodeBlock = !insideCodeBlock;
                    if (currentSection != excludedScope)
                    {
                        keptLines.Add(line);
                    }
                    continue;
                }

                if (insideCodeBlock)
                {
                    if (currentSection != excludedScope)
                    {
                        keptLines.Add(line);
                    }
                    continue;
                }

                if (DividerLineRegex().IsMatch(line))
                {
                    currentSection = SectionScope.Neutral;
                    bulletParentIndent = null;
                    bulletParentScope = SectionScope.Neutral;
                    keptLines.Add(line);
                    continue;
                }

                if (string.IsNullOrWhiteSpace(line))
                {
                    if (currentSection != excludedScope)
                    {
                        keptLines.Add(string.Empty);
                    }
                    continue;
                }

                int indent = CountLeadingIndent(line);
                Match bulletMatch = BulletLineRegex().Match(line);
                if (bulletMatch.Success)
                {
                    // Nested child bullet under a scoped parent bullet
                    if (bulletParentIndent.HasValue && indent > bulletParentIndent.Value)
                    {
                        if (bulletParentScope != excludedScope)
                        {
                            keptLines.Add(line);
                        }
                        continue;
                    }

                    bulletParentIndent = null;
                    bulletParentScope = SectionScope.Neutral;

                    string bulletText = bulletMatch.Groups[1].Value.Trim();

                    // Check if this bullet acts as a parent group (e.g., "- Desktop:" or "- Android:")
                    if (bulletText.EndsWith(':') && bulletText.Length <= 55)
                    {
                        SectionScope parentScope = ClassifyHeaderLabel(bulletText.TrimEnd(':'));
                        if (parentScope != SectionScope.Neutral)
                        {
                            bulletParentIndent = indent;
                            bulletParentScope = parentScope;
                            if (parentScope == excludedScope)
                            {
                                sawAnyExcludedScope = true;
                                continue;
                            }
                            keptLines.Add(line);
                            continue;
                        }
                    }

                    SectionScope inlineScope = ClassifyInlineBullet(bulletText, currentSection, targetScope);
                    if (inlineScope == excludedScope)
                    {
                        sawAnyExcludedScope = true;
                        continue;
                    }

                    if (inlineScope == targetScope || inlineScope == SectionScope.Shared || currentSection != excludedScope)
                    {
                        keptLines.Add(line);
                    }
                    continue;
                }

                // Non-bullet line: Reset bullet parent tracking unless blank
                bulletParentIndent = null;
                bulletParentScope = SectionScope.Neutral;

                SectionScope headerScope = TryClassifyStandaloneHeader(line);
                if (headerScope != SectionScope.Neutral)
                {
                    currentSection = headerScope;
                    if (headerScope == excludedScope)
                    {
                        sawAnyExcludedScope = true;
                        continue;
                    }
                    keptLines.Add(line);
                    continue;
                }

                if (currentSection != excludedScope)
                {
                    keptLines.Add(line);
                }
            }

            if (!sawAnyExcludedScope)
            {
                return fullBody.Trim();
            }

            return NormalizeCleanedLines(keptLines);
        }

        private static int CountLeadingIndent(string line)
        {
            int count = 0;
            foreach (char c in line)
            {
                if (c == ' ') count++;
                else if (c == '\t') count += 2;
                else break;
            }
            return count;
        }

        private static SectionScope TryClassifyStandaloneHeader(string line)
        {
            string trimmed = line.Trim();
            if (trimmed.Length == 0 || trimmed.Length > 75)
            {
                return SectionScope.Neutral;
            }

            // Do not misclassify standalone URLs as headers
            if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                return SectionScope.Neutral;
            }

            string normalized = StripMarkdownDecorators(trimmed);
            bool looksLikeHeader = trimmed.StartsWith('#') ||
                                   trimmed.EndsWith(':') ||
                                   (trimmed.StartsWith("**", StringComparison.Ordinal) && trimmed.EndsWith("**", StringComparison.Ordinal)) ||
                                   normalized.Length <= 42;

            if (!looksLikeHeader)
            {
                return SectionScope.Neutral;
            }

            return ClassifyHeaderLabel(normalized);
        }

        private static SectionScope ClassifyInlineBullet(string bulletText, SectionScope currentSection, SectionScope targetScope)
        {
            // 1. Check explicit bracket/paren tags at start or end: [Android], (PC), [Desktop], [Windows]
            Match leadTag = LeadingBracketTagRegex().Match(bulletText);
            if (leadTag.Success)
            {
                SectionScope tagScope = ClassifyTagToken(leadTag.Groups[1].Value);
                if (tagScope != SectionScope.Neutral) return tagScope;
            }

            Match trailTag = TrailingBracketTagRegex().Match(bulletText);
            if (trailTag.Success)
            {
                SectionScope tagScope = ClassifyTagToken(trailTag.Groups[1].Value);
                if (tagScope != SectionScope.Neutral) return tagScope;
            }

            // 2. Check prefix before ':' or ' - ' or ' – ' without brackets (e.g. "Desktop: ..." or "Windows - ...")
            int sepIdx = bulletText.IndexOf(':');
            int dashIdx = bulletText.IndexOf(" - ", StringComparison.Ordinal);
            if (dashIdx < 0) dashIdx = bulletText.IndexOf(" – ", StringComparison.Ordinal);

            int prefixEnd = -1;
            if (sepIdx > 0 && sepIdx <= 32) prefixEnd = sepIdx;
            else if (dashIdx > 0 && dashIdx <= 32) prefixEnd = dashIdx;

            if (prefixEnd > 0)
            {
                string prefix = StripMarkdownDecorators(bulletText[..prefixEnd]);
                SectionScope prefixScope = ClassifyHeaderLabel(prefix);
                if (prefixScope != SectionScope.Neutral) return prefixScope;
            }

            // 3. Natural language prefix check when not inside the target platform's own explicit section
            if (currentSection != targetScope)
            {
                string noUrls = UrlRegex().Replace(bulletText, string.Empty).ToLowerInvariant();
                if (StartsWithNaturalDesktopPhrase(noUrls)) return SectionScope.Desktop;
                if (StartsWithNaturalAndroidPhrase(noUrls)) return SectionScope.Android;
            }

            return SectionScope.Neutral;
        }

        private static SectionScope ClassifyTagToken(string token)
        {
            string cleaned = StripMarkdownDecorators(token);
            return ClassifyHeaderLabel(cleaned);
        }

        private static SectionScope ClassifyHeaderLabel(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return SectionScope.Neutral;

            string withoutUrls = UrlRegex().Replace(text, string.Empty);
            string lower = withoutUrls.ToLowerInvariant();

            bool hasShared = ContainsAnyKeyword(lower, SharedKeywords);
            bool hasAndroid = ContainsAnyKeyword(lower, AndroidKeywords);
            bool hasDesktop = ContainsAnyKeyword(lower, DesktopKeywords);

            if (hasShared || (hasAndroid && hasDesktop))
            {
                return SectionScope.Shared;
            }

            if (hasAndroid)
            {
                return SectionScope.Android;
            }

            if (hasDesktop)
            {
                return SectionScope.Desktop;
            }

            return SectionScope.Neutral;
        }

        private static string StripMarkdownDecorators(string text)
        {
            return text.Trim()
                .TrimStart('#', '*', '_', '~', '>', ' ')
                .TrimEnd('*', '_', '~', ':', ' ')
                .Trim();
        }

        private static bool StartsWithNaturalDesktopPhrase(string lowerText)
        {
            ReadOnlySpan<string> prefixes =
            [
                // English primary phrases
                "on desktop", "for desktop", "desktop version", "desktop build", "desktop app",
                "on windows", "for windows", "windows version", "windows build", "win x64", "win64",
                "on pc", "for pc", "pc version", "pc build", "standalone exe", "portable zip",
                "exe build", "windows exe",
                // Vietnamese fallback phrases
                "trên desktop", "cho desktop", "bản desktop", "phiên bản desktop",
                "trên pc", "cho pc", "bản pc", "dành cho pc", "bên pc",
                "trên windows", "cho windows", "bản windows", "file exe", "bản exe",
                "trên máy tính", "dành cho máy tính", "bên máy tính"
            ];

            foreach (string p in prefixes)
            {
                if (lowerText.StartsWith(p, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static bool StartsWithNaturalAndroidPhrase(string lowerText)
        {
            ReadOnlySpan<string> prefixes =
            [
                // English primary phrases
                "on android", "for android", "android version", "android build", "android app",
                "on mobile", "for mobile", "mobile version", "mobile build", "mobile app",
                "on phone", "for phone", "apk build", "apk installer", "android apk",
                // Vietnamese fallback phrases
                "trên android", "cho android", "bản android", "phiên bản android",
                "trên điện thoại", "cho điện thoại", "app điện thoại",
                "trên di động", "dành cho di động", "bản mobile", "trên mobile"
            ];

            foreach (string p in prefixes)
            {
                if (lowerText.StartsWith(p, StringComparison.Ordinal)) return true;
            }
            return false;
        }

        private static bool ContainsAnyKeyword(string lowerText, string[] keywords)
        {
            foreach (string kw in keywords)
            {
                int idx = lowerText.IndexOf(kw, StringComparison.Ordinal);
                if (idx < 0) continue;

                // Emoji or multi-word phrase matches directly
                if (kw.Contains(' ') || char.IsSurrogate(kw[0]))
                {
                    return true;
                }

                // Word boundary check so "win" doesn't match "window" unintentionally when not desktop, etc.
                bool leftOk = idx == 0 || !char.IsLetterOrDigit(lowerText[idx - 1]);
                int endIdx = idx + kw.Length;
                bool rightOk = endIdx >= lowerText.Length || !char.IsLetterOrDigit(lowerText[endIdx]);
                if (leftOk && rightOk)
                {
                    return true;
                }
            }
            return false;
        }

        private static readonly string[] AndroidKeywords =
        [
            "android", "mobile", "phone", "apk", "điện thoại", "dien thoai", "di động", "di dong", "📱"
        ];

        private static readonly string[] DesktopKeywords =
        [
            "desktop", "desktops", "windows", "win", "win64", "win-x64", "pc", "exe", "standalone", "portable",
            "máy tính", "may tinh", "💻"
        ];

        private static readonly string[] SharedKeywords =
        [
            "common", "both", "both platforms", "all platforms", "cross-platform", "cross platform",
            "shared", "universal", "all",
            "cả 2", "ca 2", "cả hai", "ca hai", "2 phiên bản", "hai phiên bản",
            "tính năng chung", "cập nhật chung", "dùng chung", "chung", "mọi nền tảng"
        ];

        private static string NormalizeCleanedLines(System.Collections.Generic.List<string> lines)
        {
            // Trim leading/trailing blanks or lone dividers
            int start = 0;
            while (start < lines.Count && (string.IsNullOrWhiteSpace(lines[start]) || DividerLineRegex().IsMatch(lines[start])))
            {
                start++;
            }

            int end = lines.Count - 1;
            while (end >= start && (string.IsNullOrWhiteSpace(lines[end]) || DividerLineRegex().IsMatch(lines[end])))
            {
                end--;
            }

            if (start > end)
            {
                return "Cải thiện hiệu năng và sửa lỗi.";
            }

            var result = new System.Text.StringBuilder();
            bool prevBlank = false;
            for (int i = start; i <= end; i++)
            {
                bool isBlank = string.IsNullOrWhiteSpace(lines[i]);
                if (isBlank)
                {
                    if (!prevBlank)
                    {
                        result.AppendLine();
                        prevBlank = true;
                    }
                }
                else
                {
                    if (result.Length > 0 && prevBlank)
                    {
                        result.AppendLine(lines[i]);
                    }
                    else
                    {
                        if (result.Length > 0) result.AppendLine();
                        result.Append(lines[i]);
                    }
                    prevBlank = false;
                }
            }

            string finalStr = result.ToString().Trim();
            return string.IsNullOrWhiteSpace(finalStr)
                ? "Cải thiện hiệu năng và sửa lỗi."
                : finalStr;
        }
    }
}

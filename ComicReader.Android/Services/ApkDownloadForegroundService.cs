using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.OS;
using AndroidX.Core.App;
using ComicReader.Services;
using FileProvider = AndroidX.Core.Content.FileProvider;

namespace ComicReader.Android.Services
{
    /// <summary>
    /// Foreground Service that reliably downloads APK updates in the background even when the user
    /// switches to another app, displaying real-time progress and completion notifications.
    /// </summary>
    [Service(ForegroundServiceType = ForegroundService.TypeDataSync, Exported = false)]
    public sealed class ApkDownloadForegroundService : Service
    {
        public const string ActionStartDownload = "com.ComicReader.DQ.action.START_UPDATE_DOWNLOAD";
        public const string ActionCancelDownload = "com.ComicReader.DQ.action.CANCEL_UPDATE_DOWNLOAD";
        public const string ExtraUrl = "extra_url";
        public const string ExtraFileName = "extra_file_name";
        public const string ExtraVersionTag = "extra_version_tag";

        public const string ProgressChannelId = "comicreader_update_progress";
        public const string StatusChannelId = "comicreader_update_status";
        public const int NotificationIdProgress = 9001;
        public const int NotificationIdStatus = 9002;

        private CancellationTokenSource? _downloadCts;
        private int _lastNotifiedPct = -1;

        public static bool IsDownloading { get; private set; }
        public static string? PendingDownloadedApkPath { get; set; }
        public static string? PendingDownloadedVersionTag { get; set; }

        public override IBinder? OnBind(Intent? intent) => null;

        public override void OnCreate()
        {
            base.OnCreate();
            EnsureNotificationChannels(this);
        }

        public override StartCommandResult OnStartCommand(Intent? intent, StartCommandFlags flags, int startId)
        {
            string? action = intent?.Action;

            if (string.Equals(action, ActionCancelDownload, StringComparison.Ordinal))
            {
                _downloadCts?.Cancel();
                IsDownloading = false;
                StopForegroundCompat(removeNotification: true);
                StopSelf();
                return StartCommandResult.NotSticky;
            }

            if (string.Equals(action, ActionStartDownload, StringComparison.Ordinal) && intent is not null)
            {
                string? url = intent.GetStringExtra(ExtraUrl);
                string? fileName = intent.GetStringExtra(ExtraFileName);
                string versionTag = intent.GetStringExtra(ExtraVersionTag) ?? string.Empty;

                if (string.IsNullOrWhiteSpace(url))
                {
                    StopSelf();
                    return StartCommandResult.NotSticky;
                }

                StartForegroundProgressNotification(versionTag, 0, "Đang chuẩn bị tải...");
                _ = RunDownloadAsync(url, fileName ?? "update.apk", versionTag);
            }

            return StartCommandResult.NotSticky;
        }

        private async Task RunDownloadAsync(string url, string fileName, string versionTag)
        {
            _downloadCts?.Cancel();
            _downloadCts = new CancellationTokenSource();
            CancellationToken ct = _downloadCts.Token;

            IsDownloading = true;
            PendingDownloadedApkPath = null;
            PendingDownloadedVersionTag = versionTag;
            _lastNotifiedPct = -1;

            try
            {
                var updater = new UpdateService();
                var progress = new Progress<(long BytesDownloaded, long TotalBytes)>(p =>
                {
                    App.NotifyAndroidUpdateProgress(p.BytesDownloaded, p.TotalBytes);

                    int pct = p.TotalBytes > 0
                        ? (int)Math.Clamp((p.BytesDownloaded * 100.0) / p.TotalBytes, 0, 100)
                        : 0;

                    if (pct != _lastNotifiedPct && (pct % 3 == 0 || pct == 100))
                    {
                        _lastNotifiedPct = pct;
                        double dlMb = p.BytesDownloaded / (1024.0 * 1024.0);
                        string detail = p.TotalBytes > 0
                            ? $"{pct}% ({dlMb:F1} / {p.TotalBytes / (1024.0 * 1024.0):F1} MB)"
                            : $"{dlMb:F1} MB";
                        UpdateProgressNotification(versionTag, pct, detail, p.TotalBytes <= 0);
                    }
                });

                string apkPath = await updater.DownloadApkAsync(url, fileName, progress, ct).ConfigureAwait(false);
                IsDownloading = false;
                PendingDownloadedApkPath = apkPath;
                PendingDownloadedVersionTag = versionTag;

                StopForegroundCompat(removeNotification: true);
                ShowDownloadCompletedNotification(apkPath, versionTag);
                App.NotifyAndroidUpdateDownloadCompleted(apkPath);
            }
            catch (System.OperationCanceledException)
            {
                IsDownloading = false;
                StopForegroundCompat(removeNotification: true);
                App.NotifyAndroidUpdateDownloadCancelled();
            }
            catch (Exception ex)
            {
                IsDownloading = false;
                StopForegroundCompat(removeNotification: true);
                ShowDownloadFailedNotification(versionTag, ex.Message);
                App.NotifyAndroidUpdateDownloadFailed($"Tải bản cập nhật thất bại: {ex.Message}");
            }
            finally
            {
                StopSelf();
            }
        }

        public static void EnsureNotificationChannels(Context context)
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.O) return;

            var mgr = (NotificationManager?)context.GetSystemService(NotificationService);
            if (mgr is null) return;

#pragma warning disable CA1416
            if (mgr.GetNotificationChannel(ProgressChannelId) is null)
            {
                var progressChannel = new NotificationChannel(
                    ProgressChannelId,
                    "Tiến trình tải cập nhật",
                    NotificationImportance.Low)
                {
                    Description = "Hiển thị phần trăm khi đang tải bản cập nhật ứng dụng"
                };
                progressChannel.SetShowBadge(false);
                mgr.CreateNotificationChannel(progressChannel);
            }

            if (mgr.GetNotificationChannel(StatusChannelId) is null)
            {
                var statusChannel = new NotificationChannel(
                    StatusChannelId,
                    "Trạng thái cập nhật",
                    NotificationImportance.Default)
                {
                    Description = "Thông báo khi tải xong hoặc cập nhật hoàn tất"
                };
                mgr.CreateNotificationChannel(statusChannel);
            }
#pragma warning restore CA1416
        }

        private Notification BuildProgressNotification(string versionTag, int pct, string detail, bool indeterminate)
        {
            PendingIntentFlags flags = Build.VERSION.SdkInt >= BuildVersionCodes.M
                ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
                : PendingIntentFlags.UpdateCurrent;

            var openAppIntent = new Intent(this, typeof(MainActivity));
            openAppIntent.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
            PendingIntent? openAppPi = PendingIntent.GetActivity(this, 0, openAppIntent, flags);

            var cancelIntent = new Intent(this, typeof(ApkDownloadForegroundService));
            cancelIntent.SetAction(ActionCancelDownload);
            PendingIntent? cancelPi = PendingIntent.GetService(this, 1, cancelIntent, flags);

            return new NotificationCompat.Builder(this, ProgressChannelId)!
                .SetContentTitle($"Đang tải bản cập nhật {versionTag}")!
                .SetContentText(detail)!
                .SetSmallIcon(global::Android.Resource.Drawable.StatSysDownload)!
                .SetOngoing(true)!
                .SetOnlyAlertOnce(true)!
                .SetProgress(100, pct, indeterminate)!
                .SetContentIntent(openAppPi)!
                .AddAction(0, "Hủy tải", cancelPi)!
                .Build()!;
        }

        private void StartForegroundProgressNotification(string versionTag, int pct, string detail)
        {
            Notification notification = BuildProgressNotification(versionTag, pct, detail, indeterminate: true);
            if (Build.VERSION.SdkInt >= BuildVersionCodes.Q)
            {
#pragma warning disable CA1416
                StartForeground(NotificationIdProgress, notification, ForegroundService.TypeDataSync);
#pragma warning restore CA1416
            }
            else
            {
                StartForeground(NotificationIdProgress, notification);
            }
        }

        private void UpdateProgressNotification(string versionTag, int pct, string detail, bool indeterminate)
        {
            var mgr = NotificationManagerCompat.From(this);
            Notification notification = BuildProgressNotification(versionTag, pct, detail, indeterminate);
            try
            {
                mgr?.Notify(NotificationIdProgress, notification);
            }
            catch
            {
                // Ignore if notification permission was revoked mid-download.
            }
        }

        private void ShowDownloadCompletedNotification(string apkPath, string versionTag)
        {
            PendingIntentFlags flags = Build.VERSION.SdkInt >= BuildVersionCodes.M
                ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
                : PendingIntentFlags.UpdateCurrent;

            PendingIntent? tapPi = null;
            bool canDirectInstall = Build.VERSION.SdkInt < BuildVersionCodes.O ||
                                    (PackageManager?.CanRequestPackageInstalls() == true);

            if (canDirectInstall && File.Exists(apkPath))
            {
                try
                {
                    var apkFile = new Java.IO.File(apkPath);
                    global::Android.Net.Uri? apkUri = FileProvider.GetUriForFile(this, $"{PackageName}.fileprovider", apkFile);
                    if (apkUri is not null)
                    {
                        var installIntent = new Intent(Intent.ActionView);
                        installIntent.SetDataAndType(apkUri, "application/vnd.android.package-archive");
                        installIntent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
                        tapPi = PendingIntent.GetActivity(this, 2, installIntent, flags);
                    }
                }
                catch
                {
                    tapPi = null;
                }
            }

            if (tapPi is null)
            {
                var openAppIntent = new Intent(this, typeof(MainActivity));
                openAppIntent.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
                tapPi = PendingIntent.GetActivity(this, 3, openAppIntent, flags);
            }

            Notification notification = new NotificationCompat.Builder(this, StatusChannelId)!
                .SetContentTitle($"Đã tải xong bản cập nhật {versionTag}")!
                .SetContentText("Chạm để chuyển sang cài đặt cập nhật ngay")!
                .SetSmallIcon(global::Android.Resource.Drawable.StatSysDownloadDone)!
                .SetAutoCancel(true)!
                .SetContentIntent(tapPi)!
                .AddAction(0, "Cập nhật ngay", tapPi)!
                .Build()!;

            try
            {
                NotificationManagerCompat.From(this)?.Notify(NotificationIdStatus, notification);
            }
            catch
            {
                // Ignore if notifications disabled.
            }
        }

        private void ShowDownloadFailedNotification(string versionTag, string error)
        {
            PendingIntentFlags flags = Build.VERSION.SdkInt >= BuildVersionCodes.M
                ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
                : PendingIntentFlags.UpdateCurrent;

            var openAppIntent = new Intent(this, typeof(MainActivity));
            openAppIntent.SetFlags(ActivityFlags.SingleTop | ActivityFlags.ClearTop);
            PendingIntent? tapPi = PendingIntent.GetActivity(this, 4, openAppIntent, flags);

            Notification notification = new NotificationCompat.Builder(this, StatusChannelId)!
                .SetContentTitle($"Tải bản cập nhật {versionTag} thất bại")!
                .SetContentText(error)!
                .SetSmallIcon(global::Android.Resource.Drawable.StatNotifyError)!
                .SetAutoCancel(true)!
                .SetContentIntent(tapPi)!
                .Build()!;

            try
            {
                NotificationManagerCompat.From(this)?.Notify(NotificationIdStatus, notification);
            }
            catch
            {
                // Ignore if notifications disabled.
            }
        }

        private void StopForegroundCompat(bool removeNotification)
        {
            if (Build.VERSION.SdkInt >= BuildVersionCodes.N)
            {
#pragma warning disable CA1416
                StopForeground(removeNotification ? StopForegroundFlags.Remove : StopForegroundFlags.Detach);
#pragma warning restore CA1416
            }
            else
            {
#pragma warning disable CS0618
                StopForeground(removeNotification);
#pragma warning restore CS0618
            }
        }
    }
}

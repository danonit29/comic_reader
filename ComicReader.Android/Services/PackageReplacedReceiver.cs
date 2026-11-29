using Android.App;
using Android.Content;
using Android.OS;
using AndroidX.Core.App;

namespace ComicReader.Android.Services
{
    /// <summary>
    /// Automatically triggered by Android immediately after the app APK finishes updating itself.
    /// Clears leftover download notifications and notifies the user that the update succeeded.
    /// </summary>
    [BroadcastReceiver(Enabled = true, Exported = true)]
    [IntentFilter(new[] { Intent.ActionMyPackageReplaced })]
    public sealed class PackageReplacedReceiver : BroadcastReceiver
    {
        public override void OnReceive(Context? context, Intent? intent)
        {
            if (context is null || !string.Equals(intent?.Action, Intent.ActionMyPackageReplaced, System.StringComparison.Ordinal))
            {
                return;
            }

            ApkDownloadForegroundService.EnsureNotificationChannels(context);

            var mgr = NotificationManagerCompat.From(context);
            try
            {
                mgr?.Cancel(ApkDownloadForegroundService.NotificationIdProgress);
                mgr?.Cancel(ApkDownloadForegroundService.NotificationIdStatus);
            }
            catch
            {
                // Ignore
            }

            string versionName = "mới";
            try
            {
#pragma warning disable CA1422, CA1416
                var pkgInfo = Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu
                    ? context.PackageManager?.GetPackageInfo(context.PackageName!, global::Android.Content.PM.PackageManager.PackageInfoFlags.Of(0L))
                    : context.PackageManager?.GetPackageInfo(context.PackageName!, 0);
#pragma warning restore CA1422, CA1416
                if (!string.IsNullOrWhiteSpace(pkgInfo?.VersionName))
                {
                    versionName = $"v{pkgInfo.VersionName}";
                }
            }
            catch
            {
                // Fallback
            }

            PendingIntentFlags flags = Build.VERSION.SdkInt >= BuildVersionCodes.M
                ? PendingIntentFlags.UpdateCurrent | PendingIntentFlags.Immutable
                : PendingIntentFlags.UpdateCurrent;

            var launchIntent = new Intent(context, typeof(MainActivity));
            launchIntent.SetFlags(ActivityFlags.NewTask | ActivityFlags.ClearTop);
            PendingIntent? launchPi = PendingIntent.GetActivity(context, 10, launchIntent, flags);

            Notification notification = new NotificationCompat.Builder(context, ApkDownloadForegroundService.StatusChannelId)!
                .SetContentTitle("Cập nhật ComicReader hoàn tất!")!
                .SetContentText($"Đã nâng cấp thành công lên phiên bản {versionName}. Chạm để mở app!")!
                .SetSmallIcon(global::Android.Resource.Drawable.StatSysDownloadDone)!
                .SetAutoCancel(true)!
                .SetContentIntent(launchPi)!
                .Build()!;

            try
            {
                mgr?.Notify(ApkDownloadForegroundService.NotificationIdStatus, notification);
            }
            catch
            {
                // Ignore if POST_NOTIFICATIONS permission not granted
            }
        }
    }
}

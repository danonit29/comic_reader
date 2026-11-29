using System;
using System.Threading.Tasks;
using Android.App;
using Android.Content;
using Android.Content.PM;
using Android.Graphics;
using Android.OS;
using Android.Provider;
using Android.Views;
using AndroidX.Core.App;
using AndroidX.Core.View;
using Avalonia;
using Avalonia.Android;
using ComicReader;
using ComicReader.Android.Services;

namespace ComicReader.Android
{
    [Activity(
        Label = "ComicReader",
        Theme = "@style/MyTheme.NoActionBar",
        Icon = "@drawable/icon",
        MainLauncher = true,
        ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode)]
    public class MainActivity : AvaloniaMainActivity<App>
    {
        private const int RequestStoragePermissionCode = 1001;
        private const int RequestNotificationPermissionCode = 1002;
        private const string PrefsName = "ComicReaderPrefs";
        private const string KeyLastSeenVersion = "last_seen_app_version";

        private bool _isNativePinching;
        private bool _blockLeftoverFingerUntilUp;
        private double _pinchStartSpan;
        private TaskCompletionSource<bool>? _storagePermissionTcs;
        private bool _awaitingSettingsReturn;
        private bool _hasPromptedStoragePermissionThisSession;
        private TaskCompletionSource<bool>? _installPermissionTcs;
        private bool _awaitingInstallSettingsReturn;
        private TaskCompletionSource<bool>? _notificationPermissionTcs;

        protected override void OnCreate(Bundle? savedInstanceState)
        {
            base.OnCreate(savedInstanceState);
            ApplySafeSystemBars();
            App.ReaderOpenStateChanged += OnReaderOpenStateChanged;
        }

        protected override void OnResume()
        {
            base.OnResume();
            ApplySafeSystemBars();

            if (_awaitingSettingsReturn)
            {
                _awaitingSettingsReturn = false;
                bool granted = AndroidStorageHelper.HasFullStorageAccess(this);
                _storagePermissionTcs?.TrySetResult(granted);
                _storagePermissionTcs = null;
            }

            if (_awaitingInstallSettingsReturn)
            {
                _awaitingInstallSettingsReturn = false;
                bool canInstall = Build.VERSION.SdkInt < BuildVersionCodes.O ||
                    (PackageManager?.CanRequestPackageInstalls() == true);
                _installPermissionTcs?.TrySetResult(canInstall);
                _installPermissionTcs = null;
            }

            // If APK finished downloading while user was in another app, trigger install when returning
            string? pendingApk = ApkDownloadForegroundService.PendingDownloadedApkPath;
            if (!ApkDownloadForegroundService.IsDownloading &&
                !string.IsNullOrWhiteSpace(pendingApk) &&
                System.IO.File.Exists(pendingApk))
            {
                ApkDownloadForegroundService.PendingDownloadedApkPath = null;
                _ = InstallApkAsync(pendingApk);
            }
        }

        public override void OnRequestPermissionsResult(int requestCode, string[] permissions, Permission[] grantResults)
        {
            base.OnRequestPermissionsResult(requestCode, permissions, grantResults);
            if (requestCode == RequestStoragePermissionCode)
            {
                bool granted = AndroidStorageHelper.HasFullStorageAccess(this);
                _storagePermissionTcs?.TrySetResult(granted);
                _storagePermissionTcs = null;
            }
            else if (requestCode == RequestNotificationPermissionCode)
            {
                bool granted = grantResults.Length > 0 && grantResults[0] == Permission.Granted;
                _notificationPermissionTcs?.TrySetResult(granted);
                _notificationPermissionTcs = null;
            }
        }

        protected override void OnDestroy()
        {
            App.ReaderOpenStateChanged -= OnReaderOpenStateChanged;
            base.OnDestroy();
        }

        public override bool DispatchTouchEvent(MotionEvent? ev)
        {
            if (ev is null || !App.IsReaderOpen)
            {
                _isNativePinching = false;
                _blockLeftoverFingerUntilUp = false;
                return base.DispatchTouchEvent(ev);
            }

            MotionEventActions action = ev.ActionMasked;
            float density = Resources?.DisplayMetrics?.Density ?? 1f;
            if (density <= 0f) density = 1f;

            if (action == MotionEventActions.Down)
            {
                _isNativePinching = false;
                _blockLeftoverFingerUntilUp = false;
                return base.DispatchTouchEvent(ev);
            }

            if (_blockLeftoverFingerUntilUp)
            {
                if (action == MotionEventActions.PointerDown && ev.PointerCount >= 2)
                {
                    _blockLeftoverFingerUntilUp = false;
                    StartNativePinch(ev, density);
                    return true;
                }

                if (action == MotionEventActions.Up || action == MotionEventActions.Cancel)
                {
                    _blockLeftoverFingerUntilUp = false;
                }
                return true;
            }

            if (!_isNativePinching && ev.PointerCount >= 2 &&
                (action == MotionEventActions.PointerDown || action == MotionEventActions.Move))
            {
                // Abort any active 1-finger scroll inside Avalonia ScrollViewer cleanly before pinching.
                using MotionEvent? cancelEv = MotionEvent.Obtain(ev);
                if (cancelEv is not null)
                {
                    cancelEv.Action = MotionEventActions.Cancel;
                    base.DispatchTouchEvent(cancelEv);
                }

                StartNativePinch(ev, density);
                return true;
            }

            if (_isNativePinching)
            {
                if ((action == MotionEventActions.PointerUp && ev.PointerCount <= 2) ||
                    action == MotionEventActions.Up ||
                    action == MotionEventActions.Cancel)
                {
                    _isNativePinching = false;
                    _blockLeftoverFingerUntilUp = action == MotionEventActions.PointerUp;
                    App.NotifyAndroidPinchEnded();
                    return true;
                }

                if (action == MotionEventActions.Move && ev.PointerCount >= 2 && _pinchStartSpan > 1.0)
                {
                    (double span, double midX, double midY) = ComputeTwoFingerGeometry(ev, density);
                    if (span > 8.0)
                    {
                        double ratio = span / _pinchStartSpan;
                        App.NotifyAndroidPinchUpdated(ratio, midX, midY);
                    }
                    return true;
                }

                return true;
            }

            return base.DispatchTouchEvent(ev);
        }

        private void StartNativePinch(MotionEvent ev, float density)
        {
            (double span, double midX, double midY) = ComputeTwoFingerGeometry(ev, density);
            _pinchStartSpan = Math.Max(span, 20.0);
            _isNativePinching = true;
            App.NotifyAndroidPinchStarted(midX, midY);
        }

        private static (double Span, double MidXDip, double MidYDip) ComputeTwoFingerGeometry(MotionEvent ev, float density)
        {
            double x0 = ev.GetX(0) / density;
            double y0 = ev.GetY(0) / density;
            double x1 = ev.GetX(1) / density;
            double y1 = ev.GetY(1) / density;
            double dx = x1 - x0;
            double dy = y1 - y0;
            double span = Math.Sqrt(dx * dx + dy * dy);
            return (span, (x0 + x1) * 0.5, (y0 + y1) * 0.5);
        }

        private void OnReaderOpenStateChanged(bool isReaderOpen)
        {
            RunOnUiThread(() =>
            {
                if (Window is not { } window) return;
                if (isReaderOpen)
                {
                    window.AddFlags(WindowManagerFlags.KeepScreenOn);
                }
                else
                {
                    window.ClearFlags(WindowManagerFlags.KeepScreenOn);
                }
            });
        }

        private void ApplySafeSystemBars()
        {
            if (Window is not { } window) return;

            WindowCompat.SetDecorFitsSystemWindows(window, false);
            window.ClearFlags(WindowManagerFlags.TranslucentStatus | WindowManagerFlags.TranslucentNavigation);
            window.AddFlags(WindowManagerFlags.DrawsSystemBarBackgrounds);

            Color darkBg = Color.ParseColor("#141414");
            window.DecorView.SetBackgroundColor(darkBg);

#pragma warning disable CA1422
            window.SetStatusBarColor(Color.Transparent);
            window.SetNavigationBarColor(darkBg);
#pragma warning restore CA1422

            var insetsController = new WindowInsetsControllerCompat(window, window.DecorView);
            insetsController.AppearanceLightStatusBars = false;
            insetsController.AppearanceLightNavigationBars = false;

            float density = Resources?.DisplayMetrics?.Density ?? 1f;
            ViewCompat.SetOnApplyWindowInsetsListener(window.DecorView, new SystemBarsInsetsListener(density));
            ViewCompat.RequestApplyInsets(window.DecorView);
        }

        private sealed class SystemBarsInsetsListener : Java.Lang.Object, IOnApplyWindowInsetsListener
        {
            private readonly float _density;

            public SystemBarsInsetsListener(float density)
            {
                _density = density > 0f ? density : 1f;
            }

            public WindowInsetsCompat OnApplyWindowInsets(global::Android.Views.View v, WindowInsetsCompat insets)
            {
                var bars = insets.GetInsets(
                    WindowInsetsCompat.Type.SystemBars() | WindowInsetsCompat.Type.DisplayCutout());

                if (bars is not null)
                {
                    double left = bars.Left / (double)_density;
                    double top = bars.Top / (double)_density;
                    double right = bars.Right / (double)_density;
                    double bottom = bars.Bottom / (double)_density;
                    App.NotifyAndroidSafeAreaChanged(new global::Avalonia.Thickness(left, top, right, bottom));
                }

                return ViewCompat.OnApplyWindowInsets(v, insets) ?? insets;
            }
        }

        private Task<bool> EnsureStoragePermissionAsync()
        {
            if (AndroidStorageHelper.HasFullStorageAccess(this))
            {
                return Task.FromResult(true);
            }

            if (_hasPromptedStoragePermissionThisSession)
            {
                return Task.FromResult(false);
            }

            _hasPromptedStoragePermissionThisSession = true;
            var tcs = new TaskCompletionSource<bool>();
            _storagePermissionTcs = tcs;

            RunOnUiThread(() =>
            {
                if (Build.VERSION.SdkInt >= BuildVersionCodes.R)
                {
                    new AlertDialog.Builder(this)
                        .SetTitle("Cấp quyền truy cập tệp")!
                        .SetMessage("Để đọc truyện lẻ, file ZIP/CBZ và thư mục đa tầng trực tiếp với tốc độ cao (không tốn bộ nhớ copy), vui lòng bật quyền 'Cho phép quản lý tất cả tệp' cho ComicReader.")!
                        .SetPositiveButton("Mở Cài Đặt", (_, _) =>
                        {
                            try
                            {
                                _awaitingSettingsReturn = true;
                                var intent = new Intent(Settings.ActionManageAppAllFilesAccessPermission);
                                intent.SetData(global::Android.Net.Uri.Parse($"package:{PackageName}"));
                                StartActivity(intent);
                            }
                            catch
                            {
                                try
                                {
                                    _awaitingSettingsReturn = true;
                                    StartActivity(new Intent(Settings.ActionManageAllFilesAccessPermission));
                                }
                                catch
                                {
                                    _awaitingSettingsReturn = false;
                                    tcs.TrySetResult(false);
                                }
                            }
                        })!
                        .SetNegativeButton("Để sau", (_, _) =>
                        {
                            tcs.TrySetResult(false);
                        })!
                        .SetCancelable(false)!
                        .Show();
                }
                else if (Build.VERSION.SdkInt >= BuildVersionCodes.M)
                {
                    ActivityCompat.RequestPermissions(
                        this,
                        new[]
                        {
                            global::Android.Manifest.Permission.ReadExternalStorage,
                            global::Android.Manifest.Permission.WriteExternalStorage
                        },
                        RequestStoragePermissionCode);
                }
                else
                {
                    tcs.TrySetResult(true);
                }
            });

            return tcs.Task;
        }

        private async Task<bool> InstallApkAsync(string apkFilePath)
        {
            if (string.IsNullOrWhiteSpace(apkFilePath) || !System.IO.File.Exists(apkFilePath))
            {
                return false;
            }

            if (Build.VERSION.SdkInt >= BuildVersionCodes.O && PackageManager?.CanRequestPackageInstalls() != true)
            {
                var tcs = new TaskCompletionSource<bool>();
                _installPermissionTcs = tcs;

                RunOnUiThread(() =>
                {
                    new AlertDialog.Builder(this)
                        .SetTitle("Cấp quyền cài đặt cập nhật")!
                        .SetMessage("Để ComicReader tự động mở trình cài đặt bản cập nhật mới, vui lòng bật quyền 'Cho phép từ nguồn này' trong màn hình tiếp theo.")!
                        .SetPositiveButton("Mở Cài Đặt", (_, _) =>
                        {
                            try
                            {
                                _awaitingInstallSettingsReturn = true;
                                var intent = new Intent(Settings.ActionManageUnknownAppSources);
                                intent.SetData(global::Android.Net.Uri.Parse($"package:{PackageName}"));
                                StartActivity(intent);
                            }
                            catch
                            {
                                _awaitingInstallSettingsReturn = false;
                                tcs.TrySetResult(false);
                            }
                        })!
                        .SetNegativeButton("Hủy", (_, _) =>
                        {
                            tcs.TrySetResult(false);
                        })!
                        .SetCancelable(false)!
                        .Show();
                });

                bool granted = await tcs.Task;
                if (!granted)
                {
                    return false;
                }
            }

            try
            {
                var apkFile = new Java.IO.File(apkFilePath);
                global::Android.Net.Uri? apkUri = global::AndroidX.Core.Content.FileProvider.GetUriForFile(
                    this,
                    $"{PackageName}.fileprovider",
                    apkFile);

                if (apkUri is null) return false;

                var installIntent = new Intent(Intent.ActionView);
                installIntent.SetDataAndType(apkUri, "application/vnd.android.package-archive");
                installIntent.AddFlags(ActivityFlags.GrantReadUriPermission | ActivityFlags.NewTask);
                StartActivity(installIntent);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task StartApkDownloadServiceAsync(string url, string fileName, string versionTag)
        {
            await RequestPostNotificationsPermissionIfNeededAsync();

            var intent = new Intent(this, typeof(ApkDownloadForegroundService));
            intent.SetAction(ApkDownloadForegroundService.ActionStartDownload);
            intent.PutExtra(ApkDownloadForegroundService.ExtraUrl, url);
            intent.PutExtra(ApkDownloadForegroundService.ExtraFileName, fileName);
            intent.PutExtra(ApkDownloadForegroundService.ExtraVersionTag, versionTag);

            if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
            {
#pragma warning disable CA1416
                StartForegroundService(intent);
#pragma warning restore CA1416
            }
            else
            {
                StartService(intent);
            }
        }

        private void CancelApkDownloadService()
        {
            var intent = new Intent(this, typeof(ApkDownloadForegroundService));
            intent.SetAction(ApkDownloadForegroundService.ActionCancelDownload);
            StartService(intent);
        }

        private Task<bool> RequestPostNotificationsPermissionIfNeededAsync()
        {
            if (Build.VERSION.SdkInt < BuildVersionCodes.Tiramisu)
            {
                return Task.FromResult(true);
            }

            if (AndroidX.Core.Content.ContextCompat.CheckSelfPermission(this, global::Android.Manifest.Permission.PostNotifications)
                == Permission.Granted)
            {
                return Task.FromResult(true);
            }

            var tcs = new TaskCompletionSource<bool>();
            _notificationPermissionTcs = tcs;

            RunOnUiThread(() =>
            {
#pragma warning disable CA1416
                ActivityCompat.RequestPermissions(
                    this,
                    new[] { global::Android.Manifest.Permission.PostNotifications },
                    RequestNotificationPermissionCode);
#pragma warning restore CA1416
            });

            return tcs.Task;
        }

        private void InitializeAppVersionMetadata()
        {
            App.AndroidCacheDirectory = CacheDir?.AbsolutePath;
            try
            {
#pragma warning disable CA1422, CA1416
                var pkgInfo = Build.VERSION.SdkInt >= BuildVersionCodes.Tiramisu
                    ? PackageManager?.GetPackageInfo(PackageName!, PackageManager.PackageInfoFlags.Of(0L))
                    : PackageManager?.GetPackageInfo(PackageName!, 0);
#pragma warning restore CA1422, CA1416
                if (!string.IsNullOrWhiteSpace(pkgInfo?.VersionName))
                {
                    App.CurrentAppVersion = pkgInfo.VersionName;
                }
            }
            catch
            {
                // Keep fallback
            }

            try
            {
                ISharedPreferences? prefs = GetSharedPreferences(PrefsName, FileCreationMode.Private);
                if (prefs is not null)
                {
                    string? lastSeen = prefs.GetString(KeyLastSeenVersion, null);
                    Version currentVer = ComicReader.Services.UpdateService.ParseVersionString(App.CurrentAppVersion);
                    if (!string.IsNullOrWhiteSpace(lastSeen))
                    {
                        Version lastVer = ComicReader.Services.UpdateService.ParseVersionString(lastSeen);
                        if (currentVer > lastVer)
                        {
                            App.JustUpdatedToVersion = $"v{currentVer}";
                        }
                    }

                    if (!string.Equals(lastSeen, App.CurrentAppVersion, StringComparison.Ordinal))
                    {
                        prefs.Edit()?.PutString(KeyLastSeenVersion, App.CurrentAppVersion)?.Apply();
                    }
                }
            }
            catch
            {
                // Ignore prefs error
            }
        }

        protected override AppBuilder CustomizeAppBuilder(AppBuilder builder)
        {
            InitializeAppVersionMetadata();
            App.NativePdfRendererFactory = static () => new AndroidNativePdfRenderer();
            App.ResolveAndroidUriToLocalPath = uri => AndroidStorageHelper.ResolveContentUriToLocalPath(this, uri);
            App.EnsureAndroidStoragePermissionAsync = EnsureStoragePermissionAsync;
            App.InstallAndroidApkAsync = InstallApkAsync;
            App.StartAndroidApkDownloadServiceAsync = StartApkDownloadServiceAsync;
            App.CancelAndroidApkDownloadService = CancelApkDownloadService;
            return base.CustomizeAppBuilder(builder)
                .WithInterFont();
        }
    }
}

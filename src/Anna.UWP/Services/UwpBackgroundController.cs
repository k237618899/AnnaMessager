using System;
using System.Threading;
using System.Threading.Tasks;
using Windows.ApplicationModel.Background;
using Windows.ApplicationModel.Core;
using Windows.ApplicationModel.ExtendedExecution;
using Windows.Foundation.Metadata;
using Windows.UI.Core;
using Anna.Core.Abstractions;

namespace Anna.UWP.Services
{
    public sealed class UwpBackgroundController : IDisposable
    {
        public const string BackgroundTaskName = "AnnaBackgroundPollTask";

        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);
        private ExtendedExecutionSession _extendedSession;
        private bool _keepBackgroundConnection;
        private bool _enableNotifications = true;
        private bool _disposed;
        private string _statusText = "背景模式：預設每 15 分鐘定時檢查 (模式 B)";

        public bool KeepBackgroundConnection => _keepBackgroundConnection;
        public string StatusText => _statusText;

        public event EventHandler StatusChanged;

        public Task ApplyPreferencesAsync(AppPreferences prefs)
        {
            if (prefs == null || _disposed) return Task.CompletedTask;
            _keepBackgroundConnection = prefs.KeepBackgroundConnection;
            _enableNotifications = prefs.EnableNotifications;
            return ReconcileModeAsync();
        }

        public Task OnSuspendingOrBackgroundingAsync()
        {
            if (_disposed || !_keepBackgroundConnection || _extendedSession != null)
            {
                return Task.CompletedTask;
            }
            return ReconcileModeAsync();
        }

        public Task OnResumedAsync()
        {
            if (_disposed) return Task.CompletedTask;
            if (_keepBackgroundConnection && _extendedSession == null)
            {
                return ReconcileModeAsync();
            }
            return Task.CompletedTask;
        }

        private async Task ReconcileModeAsync()
        {
            await _gate.WaitAsync().ConfigureAwait(false);
            try
            {
                if (_disposed) return;

                if (_keepBackgroundConnection)
                {
                    UnregisterTimeTrigger();
                    var allowed = await EnsureExtendedExecutionOnUiAsync().ConfigureAwait(false);
                    SetStatus(allowed
                        ? "模式 A 已啟用：背景長連線保活中（需在手機「電池設定」允許永遠於背景執行）"
                        : "模式 A 啟用受限：系統拒絕延長執行，請至系統電池設定允許背景執行");
                }
                else
                {
                    await ReleaseExtendedExecutionOnUiAsync().ConfigureAwait(false);
                    if (!_enableNotifications)
                    {
                        UnregisterTimeTrigger();
                        SetStatus("通知已關閉：未啟用背景輪詢");
                    }
                    else
                    {
                        var statusMsg = await EnsureTimeTriggerRegisteredAsync().ConfigureAwait(false);
                        SetStatus(statusMsg);
                    }
                }
            }
            finally
            {
                _gate.Release();
            }
        }

        private async Task<bool> EnsureExtendedExecutionOnUiAsync()
        {
            var tcs = new TaskCompletionSource<bool>();
            await RunOnUiAsync(async () =>
            {
                try
                {
                    if (_extendedSession != null)
                    {
                        tcs.TrySetResult(true);
                        return;
                    }

                    var session = new ExtendedExecutionSession
                    {
                        Reason = ExtendedExecutionReason.Unspecified,
                        Description = "Keep AnnaNext message WebSocket connection alive in background"
                    };
                    session.Revoked += OnExtendedSessionRevoked;

                    var result = await session.RequestExtensionAsync().AsTask().ConfigureAwait(true);
                    if (result == ExtendedExecutionResult.Allowed)
                    {
                        _extendedSession = session;
                        tcs.TrySetResult(true);
                    }
                    else
                    {
                        session.Revoked -= OnExtendedSessionRevoked;
                        session.Dispose();
                        tcs.TrySetResult(false);
                    }
                }
                catch
                {
                    tcs.TrySetResult(false);
                }
            }).ConfigureAwait(false);

            return await tcs.Task.ConfigureAwait(false);
        }

        private Task ReleaseExtendedExecutionOnUiAsync()
        {
            return RunOnUiAsync(() =>
            {
                ReleaseExtendedExecutionCore();
                return Task.CompletedTask;
            });
        }

        private void ReleaseExtendedExecutionCore()
        {
            var session = _extendedSession;
            _extendedSession = null;
            if (session != null)
            {
                session.Revoked -= OnExtendedSessionRevoked;
                try { session.Dispose(); } catch { }
            }
        }

        private void OnExtendedSessionRevoked(object sender, ExtendedExecutionRevokedEventArgs args)
        {
            if (ReferenceEquals(sender, _extendedSession))
            {
                ReleaseExtendedExecutionCore();
                SetStatus($"模式 A 已由系統暫停（{args.Reason}），切回前景後將自動重連保活");
            }
        }

        private static async Task<string> EnsureTimeTriggerRegisteredAsync()
        {
            try
            {
                if (!ApiInformation.IsMethodPresent("Windows.UI.Xaml.Application", "OnBackgroundActivated"))
                {
                    return "模式 B 需 Windows 10 1607 (14393) 以上系統支援單程序背景輪詢";
                }

                var access = await BackgroundExecutionManager.RequestAccessAsync().AsTask().ConfigureAwait(false);
                UnregisterTimeTrigger();

                if (access == BackgroundAccessStatus.DeniedByUser || access == BackgroundAccessStatus.DeniedBySystemPolicy)
                {
                    return "模式 B 受限：系統禁止背景工作，請至手機「電池／背景應用程式」允許 AnnaNext";
                }

                var builder = new BackgroundTaskBuilder
                {
                    Name = BackgroundTaskName
                };
                builder.SetTrigger(new TimeTrigger(15, false));
                builder.AddCondition(new SystemCondition(SystemConditionType.InternetAvailable));
                builder.Register();

                return "模式 B 已啟用：每 15 分鐘背景定時檢查新訊息（最省電）";
            }
            catch (Exception ex)
            {
                return "模式 B 註冊失敗：" + ex.Message;
            }
        }

        private static void UnregisterTimeTrigger()
        {
            try
            {
                foreach (var task in BackgroundTaskRegistration.AllTasks.Values)
                {
                    if (string.Equals(task.Name, BackgroundTaskName, StringComparison.Ordinal))
                    {
                        task.Unregister(true);
                    }
                }
            }
            catch
            {
            }
        }

        private static async Task RunOnUiAsync(Func<Task> action)
        {
            try
            {
                var dispatcher = CoreApplication.MainView.Dispatcher;
                if (dispatcher == null || dispatcher.HasThreadAccess)
                {
                    await action().ConfigureAwait(false);
                    return;
                }

                var tcs = new TaskCompletionSource<bool>();
                await dispatcher.RunAsync(CoreDispatcherPriority.Normal, async () =>
                {
                    try
                    {
                        await action().ConfigureAwait(true);
                        tcs.TrySetResult(true);
                    }
                    catch
                    {
                        tcs.TrySetResult(false);
                    }
                }).AsTask().ConfigureAwait(false);
                await tcs.Task.ConfigureAwait(false);
            }
            catch
            {
            }
        }

        private void SetStatus(string text)
        {
            _statusText = text ?? string.Empty;
            StatusChanged?.Invoke(this, EventArgs.Empty);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseExtendedExecutionCore();
            _gate.Dispose();
        }
    }
}

using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Nolvus.Browser.Core;
using Nolvus.Core.Enums;
using Nolvus.Core.Errors;
using Nolvus.Core.Events;
using Nolvus.Core.Interfaces;
using Nolvus.Core.Services;
using Xilium.CefGlue.Avalonia;
using Xilium.CefGlue.Common.Events;

namespace Nolvus.Browser
{
    public partial class BrowserWindow : Window, IBrowserInstance
    {
        private readonly AvaloniaCefBrowser _cef;
        private string _initialUrl;
        private volatile bool _canClose;
        private int _closeRequested;
        private readonly TaskCompletionSource<object?> _closedTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public event OnBrowserClosedHandler? OnBrowserClosed;

        public BrowserWindow(string initialUrl = "about:blank")
        {
            InitializeComponent();

            _initialUrl = initialUrl;

            TitleBar.Title = "Nolvus Browser";
            TitleBar.CloseRequested += (_, __) => CloseBrowser();
            TitleBar.PointerPressed += OnTitleBarPointerPressed;

            _cef = new AvaloniaCefBrowser();
            BrowserHost.Children.Add(_cef);

            _cef.TitleChanged += (_, title) =>
                Dispatcher.UIThread.Post(() => TitleBar.Title = title);

            Opened += OnOpened;

            Closing += (_, e) =>
            {
                if (!_canClose)
                {
                    e.Cancel = true;
                    CloseBrowser();
                    return;
                }

                if (Interlocked.CompareExchange(ref _closeRequested, 0, 0) == 0)
                {
                    e.Cancel = true;
                    CloseBrowser();
                }
            };

            Closed += (_, __) =>
            {
                try { DisposeCefIfNeeded(); } catch { }

                _closedTcs.TrySetResult(null);
                OnBrowserClosed?.Invoke(this, EventArgs.Empty);
            };
        }

        private void OnOpened(object? sender, EventArgs e)
        {
            if (!string.IsNullOrWhiteSpace(_initialUrl) && _initialUrl != "about:blank")
                NavigateInternal(_initialUrl);
        }

        private void OnTitleBarPointerPressed(object? sender, PointerPressedEventArgs e)
        {
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
                BeginMoveDrag(e);
        }

        private Task WaitForClosedAsync() => _closedTcs.Task;

        private async Task<T> AwaitOrClosed<T>(Task<T> task)
        {
            var finished = await Task.WhenAny(task, _closedTcs.Task).ConfigureAwait(false);

            if (finished != task)
                throw new BrowserClosedException();

            return await task.ConfigureAwait(false);
        }

        private void NavigateInternal(string url)
        {
            _cef.Address = url;
        }

        public void Navigate(string link, string title = null)
        {
            _canClose = true;

            _initialUrl = link;
            Dispatcher.UIThread.Post(() =>
            {
                if (!string.IsNullOrWhiteSpace(title))
                    TitleBar.Title = title;

                NavigateInternal(link);
            });
        }

        public void CloseBrowser()
        {
            if (Interlocked.Exchange(ref _closeRequested, 1) != 0)
                return;

            _canClose = true;

            Dispatcher.UIThread.Post(() =>
            {
                DisposeCefIfNeeded();

                try { Close(); } catch { }
            });
        }

        public async Task NexusSSOAuthentication(string id, string slug)
        {
            _canClose = true;

            var startUrl = $"https://www.nexusmods.com/sso?id={id}&application={slug}";
            var tcs = new TaskCompletionSource<object?>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            void Handler(object? sender, LoadEndEventArgs e)
            {
                if (!e.Frame.IsMain)
                    return;

                var url = e.Frame.Url ?? string.Empty;

                if (url.Contains("https://www.nexusmods.com/oauth/callback?", StringComparison.OrdinalIgnoreCase))
                {
                    Dispatcher.UIThread.Post(() => NavigateInternal(startUrl));
                    return;
                }

                if (url.Contains("https://www.nexusmods.com/SSOauthorised?", StringComparison.OrdinalIgnoreCase))
                    tcs.TrySetResult(null);
            }

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                TitleBar.Title = "Nexus SSO Authentication";
                _cef.LoadEnd += Handler;
                NavigateInternal(startUrl);
            });

            try
            {
                await AwaitOrClosed(tcs.Task).ConfigureAwait(false);
            }
            finally
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    try { _cef.LoadEnd -= Handler; } catch { }
                });

                CloseBrowser();
                await WaitForClosedAsync().ConfigureAwait(false);
            }
        }

        public async Task AwaitUserDownload(string link, string fileName, DownloadProgressChangedHandler progress)
        {
            _canClose = true;

            var site = DetectSiteFromUrl(link);

            var handler = new ChromeDownloaderHandler(downloadLinkOnly: false);
            if (progress != null)
                handler.DownloadProgressChanged += progress;

            var downloadTcs = new TaskCompletionSource<object?>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            var mainLoadTcs = new TaskCompletionSource<object?>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            void Completed(object? s, FileDownloadRequestEvent e)
                => downloadTcs.TrySetResult(null);

            void LoadEnd(object? s, LoadEndEventArgs e)
            {
                if (!e.Frame.IsMain)
                    return;

                _cef.LoadEnd -= LoadEnd;
                mainLoadTcs.TrySetResult(null);
            }

            void LoadingStateChanged(object? s, LoadingStateChangeEventArgs e)
            {
                if (!e.IsLoading)
                {
                    _cef.LoadingStateChange -= LoadingStateChanged;
                    mainLoadTcs.TrySetResult(null);
                }
            }

            handler.OnFileDownloadCompleted += Completed;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                _cef.DownloadHandler = handler;
                _cef.LoadEnd += LoadEnd;

                if (site == WebSite.EnbDev)
                    _cef.LoadingStateChange += LoadingStateChanged;

                NavigateInternal(link);
            });

            try
            {
                await AwaitOrClosed(mainLoadTcs.Task).ConfigureAwait(false);

                if (site == WebSite.EnbDev)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var script = ScriptManager.GetHandleENBDev(fileName);
                        _cef.ExecuteJavaScript(script);
                    });
                }

                await AwaitOrClosed(downloadTcs.Task).ConfigureAwait(false);

                await Dispatcher.UIThread.InvokeAsync(CloseBrowser);
                await WaitForClosedAsync().ConfigureAwait(false);
            }
            finally
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    try { _cef.LoadEnd -= LoadEnd; } catch { }
                    try { _cef.LoadingStateChange -= LoadingStateChanged ; } catch { }
                });

                handler.OnFileDownloadCompleted -= Completed;

                if (progress != null)
                    handler.DownloadProgressChanged -= progress;
            }
        }

        private static WebSite DetectSiteFromUrl(string url)
        {
            if (url.Contains("enbdev.com", StringComparison.OrdinalIgnoreCase))
                return WebSite.EnbDev;

            if (url.Contains("nexusmods.com", StringComparison.OrdinalIgnoreCase))
                return WebSite.Nexus;

            return WebSite.Other;
        }

        public async Task<string> GetNexusManualDownloadLink(string modName, string link, string nexusModId)
        {
            _canClose = true;

            var handler = new LinkOnlyDownloadHandler();

            var tcs = new TaskCompletionSource<string>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            var mainLoadTcs = new TaskCompletionSource<object?>(
                TaskCreationOptions.RunContinuationsAsynchronously);

            void Requested(object? s, FileDownloadRequestEvent e)
            {
                if (!string.IsNullOrWhiteSpace(e.DownloadUrl))
                    tcs.TrySetResult(e.DownloadUrl);
            }

            void LoadEnd(object? s, LoadEndEventArgs e)
            {
                if (!e.Frame.IsMain)
                    return;

                _cef.LoadEnd -= LoadEnd;
                mainLoadTcs.TrySetResult(null);
            }

            handler.OnFileDownloadRequest += Requested;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                TitleBar.Title = $"Manual download [{modName}]";
                _cef.DownloadHandler = handler;
                _cef.LoadEnd += LoadEnd;
                NavigateInternal(link);
            });

            string result;
            try
            {
                await AwaitOrClosed(mainLoadTcs.Task).ConfigureAwait(false);

                if (ServiceSingleton.Settings.NexusAutoClick)
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        _cef.ExecuteJavaScript(ScriptManager.GetClickNexusSlowDownload());
                        _cef.ExecuteJavaScript(ScriptManager.GetClickNexusStandardDownload());
                    });
                }
                result = await AwaitOrClosed(tcs.Task).ConfigureAwait(false);
            }
            finally
            {
                handler.OnFileDownloadRequest -= Requested;

                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    try { _cef.LoadEnd -= LoadEnd; } catch { }
                });

                await Dispatcher.UIThread.InvokeAsync(CloseBrowser);
                await WaitForClosedAsync().ConfigureAwait(false);
            }

            return result;
        }

        private void DisposeCefIfNeeded()
        {
            if (!Dispatcher.UIThread.CheckAccess())
            {
                Dispatcher.UIThread.Post(DisposeCefIfNeeded);
                return;
            }

            try 
            {
                BrowserHost.Children.Remove(_cef);
            } 
            catch { }

            try 
            {
                _cef.Dispose();
            }
            catch { }
        }

        private sealed class LinkOnlyDownloadHandler : Xilium.CefGlue.Common.Handlers.DownloadHandler
        {
            public event OnFileDownloadRequestedHandler? OnFileDownloadRequest;

            protected override void OnBeforeDownload(Xilium.CefGlue.CefBrowser browser, Xilium.CefGlue.CefDownloadItem downloadItem, string name, Xilium.CefGlue.CefBeforeDownloadCallback callback)
            {
                OnFileDownloadRequest?.Invoke(this, new FileDownloadRequestEvent(downloadItem.Url));
            }

            protected override void OnDownloadUpdated(Xilium.CefGlue.CefBrowser browser, Xilium.CefGlue.CefDownloadItem downloadItem, Xilium.CefGlue.CefDownloadItemCallback callback)
            {
            }
        }

        private void ShowLoading()
        {
            LoadingOverlay.IsVisible = true;
            BrowserHost.IsVisible = false;
        }

        private void HideLoading()
        {
            LoadingOverlay.IsVisible = false;
            BrowserHost.IsVisible = true;
        }
    }
}
